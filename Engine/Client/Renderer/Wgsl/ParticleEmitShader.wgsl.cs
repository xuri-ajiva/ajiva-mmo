using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Spawns particles into free pool slots popped from the dead list.
/// Mode 0 processes CPU-queued <see cref="ParticleEmitBatch"/> items; mode 1 processes GPU-generated
/// <see cref="ParticleSubRequest"/> items from the previous frame.
/// </summary>
[GenerateShader]
[WgslImport(typeof(Particle))]
[WgslImport(typeof(ParticlesBuffer))]
[WgslImport(typeof(ParticleTypeGpu))]
[WgslImport(typeof(ParticleTypesBuffer))]
[WgslImport(typeof(ParticleEmitBatch))]
[WgslImport(typeof(ParticleEmitBatchesBuffer))]
[WgslImport(typeof(ParticleSubRequest))]
[WgslImport(typeof(ParticleSubRequestsBuffer))]
[WgslImport(typeof(ParticleEmitUniforms))]
[WgslImport(typeof(U32Buffer))]
[WgslImport(typeof(AtomicU32Buffer))]
[WgslImport(typeof(ParticleCommon))]
public partial class ParticleEmitShader
{
    [Group(0), BindingMode(BindingType.Uniform)]
    private ParticleEmitUniforms ub;

    [Group(0), BindingMode(BindingType.Storage)]
    private ParticlesBuffer particles;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private U32Buffer deadList;

    [Group(0), BindingMode(BindingType.Storage)]
    private AtomicU32Buffer counters;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ParticleTypesBuffer types;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ParticleEmitBatchesBuffer batches;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ParticleSubRequestsBuffer requests;

    [ComputeShader]
    [WorkgroupSize(64)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        var threadIdx = id.x;
        var spawn = false;
        var pos = vec3(0.0f);
        var dir = vec3(0.0f, 1.0f, 0.0f);
        var origin = vec3(0.0f);
        var tint = vec4(1.0f);
        var typeIndex = 0u;
        var speedMin = 1.0f;
        var speedMax = 1.0f;
        var spread = 0.2f;
        var sizeScale = 1.0f;
        var lifeScale = 1.0f;
        var randomHue = 0.0f;
        var seed = ParticleCommon.PcgHash(threadIdx ^ ub.FrameSeed ^ 0x9E3779B9u);

        if (ub.Mode == 0u)
        {
            if (threadIdx < ub.TotalThreads)
            {
                // Linear scan over this frame's CPU batches (typically a handful).
                var found = false;
                var batchIdx = 0u;
                for (var i = 0u; i < ub.BatchCount && !found; i++)
                {
                    var b = batches.Items[i];
                    if (threadIdx >= b.FirstThread && threadIdx < b.FirstThread + b.Count)
                    {
                        batchIdx = i;
                        found = true;
                    }
                }

                if (found)
                {
                    var batch = batches.Items[batchIdx];
                    var localIdx = threadIdx - batch.FirstThread;
                    seed = ParticleCommon.PcgHash(batch.Seed ^ (localIdx * 2654435761u) ^ ub.FrameSeed);
                    var r = ParticleCommon.Rand3(seed);
                    var offset = vec3(0.0f);
                    if (batch.Shape == 1u) // Sphere
                    {
                        var u = r.x * 2.0f - 1.0f;
                        var phi = r.y * 6.283185307f;
                        var rad = pow(r.z, 0.33333334f);
                        var s = sqrt(max(0.0f, 1.0f - u * u));
                        offset = vec3(s * cos(phi), u, s * sin(phi)) * rad * batch.ShapeSize;
                    }
                    else if (batch.Shape == 2u) // Box
                    {
                        offset = (r * 2.0f - 1.0f) * batch.ShapeSize;
                    }
                    else if (batch.Shape == 3u) // Disc (XZ)
                    {
                        var phi = r.x * 6.283185307f;
                        var rad = sqrt(r.y);
                        offset = vec3(cos(phi) * rad * batch.ShapeSize.x, (r.z * 2.0f - 1.0f) * batch.ShapeSize.y,
                            sin(phi) * rad * batch.ShapeSize.z);
                    }
                    else if (batch.Shape == 4u) // Line along shapeSize
                    {
                        offset = batch.ShapeSize * r.x;
                    }

                    pos = batch.Position + offset;
                    dir = batch.Direction;
                    origin = batch.Position + batch.OriginOffset;
                    tint = batch.ColorTint;
                    typeIndex = batch.TypeIndex;
                    speedMin = batch.SpeedMin;
                    speedMax = batch.SpeedMax;
                    spread = batch.SpreadAngle;
                    sizeScale = batch.SizeScale;
                    lifeScale = batch.LifeScale;
                    randomHue = batch.RandomHue;
                    spawn = true;
                }
            }
        }
        else
        {
            const u32 maxSubCount = 64u;
            var reqCount = min(atomicLoad(ref counters.Items[ub.RequestCountIndex]), ub.MaxRequests);
            var reqIdx = threadIdx / maxSubCount;
            var localIdx = threadIdx % maxSubCount;
            if (reqIdx < reqCount)
            {
                var req = requests.Items[ub.RequestReadOffset + reqIdx];
                if (localIdx < req.Count)
                {
                    seed = ParticleCommon.PcgHash(req.Seed ^ (localIdx * 2654435761u) ^ ub.FrameSeed);
                    pos = req.Position;
                    dir = req.Direction;
                    origin = req.Position;
                    tint = vec4(1.0f);
                    typeIndex = req.TypeIndex;
                    speedMin = req.Speed * 0.6f;
                    speedMax = req.Speed * 1.2f;
                    spread = req.Spread;
                    sizeScale = 1.0f;
                    lifeScale = 1.0f;
                    randomHue = req.RandomHue;
                    spawn = true;
                }
            }
        }

        if (spawn)
        {
            // Pop a free slot from the dead stack; restore if empty (unsigned underflow).
            var prevDead = atomicSub(ref counters.Items[4], 1u);
            if (prevDead == 0u || prevDead > ub.MaxParticles)
            {
                atomicAdd(ref counters.Items[4], 1u);
            }
            else
            {
                var slot = deadList.Items[prevDead - 1u];
                var pType = types.Items[typeIndex];
                var u1 = ParticleCommon.Rand3(seed + 17u);
                var u2 = ParticleCommon.Rand3(seed + 53u);

                var velDir = ParticleCommon.SampleCone(dir, spread, u1.xy);
                var speed = mix(speedMin, speedMax, u1.z);
                var lifetime = max(0.05f, mix(pType.SpawnDefaults.x, pType.SpawnDefaults.y, u2.x) * lifeScale);
                var spin = mix(pType.SpawnDefaults.z, pType.SpawnDefaults.w, u2.y);
                var rotation = u2.z * 6.283185307f;

                if (randomHue > 0.0f)
                {
                    var hueColor = ParticleCommon.HueToRgb(ParticleCommon.Rand01(seed + 97u));
                    tint = vec4(mix(tint.rgb, tint.rgb * hueColor, clamp(randomHue, 0.0f, 1.0f)), tint.a);
                }

                particles.Items[slot] = new Particle(
                    pos,
                    0.0f,
                    velDir * speed,
                    lifetime,
                    origin,
                    seed,
                    tint,
                    rotation,
                    spin,
                    pType.SizeAndShape.x * sizeScale,
                    typeIndex & 255u,
                    vec3(0.0f),
                    0.0f,
                    vec3(0.0f),
                    0.0f,
                    vec4(0.0f, 0.0f, 0.0f, 1.0f)
                );
            }
        }
    }
}
