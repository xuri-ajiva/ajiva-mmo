using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Accumulates light-emitting alive particles into a 3-tier world-snapped 3D clipmap (near 1.5 m, mid 4.5 m, far
/// 13.5 m) using fixed-point atomics so nearby particles light surfaces individually while distant swarms merge into
/// fewer, larger, non-flickering lights.
/// </summary>
[GenerateShader]
[WgslImport(typeof(Particle))]
[WgslImport(typeof(ParticlesBuffer))]
[WgslImport(typeof(ParticleTypeGpu))]
[WgslImport(typeof(ParticleTypesBuffer))]
[WgslImport(typeof(U32Buffer))]
[WgslImport(typeof(AtomicU32Buffer))]
[WgslImport(typeof(ParticleLightUniforms))]
public partial class ParticleLightAccumShader
{
    [Group(0), BindingMode(BindingType.Uniform)]
    private ParticleLightUniforms ub;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ParticlesBuffer particles;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private U32Buffer aliveList;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private U32Buffer counters;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ParticleTypesBuffer types;

    // 896 cells x 9 atomic<u32> words: weightSum, posX, posY, posZ, r, g, b, maxRadius, maxEnergy.
    [Group(0), BindingMode(BindingType.Storage)]
    private AtomicU32Buffer lightCells;

    [ComputeShader]
    [WorkgroupSize(64)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        var aliveCount = min(counters.Items[1], ub.MaxParticles);
        var idx = id.x;
        if (idx < aliveCount)
        {
            var slot = aliveList.Items[idx];
            var p = particles.Items[slot];
            var pType = types.Items[p.TypeAndFlags & 255u];
            var lightRadius = pType.LightParams.x;
            var lightIntensity = pType.LightParams.y;
            if (lightRadius > 0.0f && lightIntensity > 0.0f)
            {
                var t = clamp(p.Age / max(p.Lifetime, 1e-4f), 0.0f, 1.0f);
                var fadeIn = pType.EmissiveStart.a;
                var fadeOut = pType.EmissiveEnd.a;
                var env = 1.0f;
                if (fadeIn > 1e-4f)
                {
                    env = env * clamp(t / fadeIn, 0.0f, 1.0f);
                }

                if (fadeOut > 1e-4f)
                {
                    env = env * clamp((1.0f - t) / fadeOut, 0.0f, 1.0f);
                }

                var emissive = mix(pType.EmissiveStart.rgb, pType.EmissiveEnd.rgb, t) * p.ColorTint.rgb * env;
                var lightRgb = max(emissive * lightIntensity, vec3(0.0f));
                var lum = max(lightRgb.r, max(lightRgb.g, lightRgb.b));
                if (lum > 1e-3f)
                {
                    // Pick the finest world-snapped tier whose volume contains p.Position.
                    var cellIndex = 0xFFFFFFFFu;
                    var localFrac = vec3(0.5f);

                    var rel0 = (p.Position - ub.Tier0OriginAndSize.xyz) / ub.Tier0OriginAndSize.w;
                    if (rel0.x >= 0.0f && rel0.x < 8.0f && rel0.y >= 0.0f && rel0.y < 6.0f && rel0.z >= 0.0f && rel0.z < 8.0f)
                    {
                        var c0 = vec3u(floor(rel0));
                        cellIndex = (c0.y * 8u + c0.z) * 8u + c0.x;
                        localFrac = fract(rel0);
                    }
                    else
                    {
                        var rel1 = (p.Position - ub.Tier1OriginAndSize.xyz) / ub.Tier1OriginAndSize.w;
                        if (rel1.x >= 0.0f && rel1.x < 8.0f && rel1.y >= 0.0f && rel1.y < 4.0f && rel1.z >= 0.0f && rel1.z < 8.0f)
                        {
                            var c1 = vec3u(floor(rel1));
                            cellIndex = 384u + (c1.y * 8u + c1.z) * 8u + c1.x;
                            localFrac = fract(rel1);
                        }
                        else
                        {
                            var rel2 = (p.Position - ub.Tier2OriginAndSize.xyz) / ub.Tier2OriginAndSize.w;
                            if (rel2.x >= 0.0f && rel2.x < 8.0f && rel2.y >= 0.0f && rel2.y < 4.0f && rel2.z >= 0.0f && rel2.z < 8.0f)
                            {
                                var c2 = vec3u(floor(rel2));
                                cellIndex = 640u + (c2.y * 8u + c2.z) * 8u + c2.x;
                                localFrac = fract(rel2);
                            }
                        }
                    }

                    if (cellIndex != 0xFFFFFFFFu)
                    {
                        var w = u32(clamp(lum * 32.0f, 1.0f, 512.0f));
                        var baseIdx = cellIndex * 9u;
                        atomicAdd(ref lightCells.Items[baseIdx + 0u], w);
                        atomicAdd(ref lightCells.Items[baseIdx + 1u], u32(clamp(localFrac.x, 0.0f, 1.0f) * 255.0f) * w);
                        atomicAdd(ref lightCells.Items[baseIdx + 2u], u32(clamp(localFrac.y, 0.0f, 1.0f) * 255.0f) * w);
                        atomicAdd(ref lightCells.Items[baseIdx + 3u], u32(clamp(localFrac.z, 0.0f, 1.0f) * 255.0f) * w);
                        atomicAdd(ref lightCells.Items[baseIdx + 4u], u32(clamp(lightRgb.r * 64.0f, 0.0f, 65535.0f)));
                        atomicAdd(ref lightCells.Items[baseIdx + 5u], u32(clamp(lightRgb.g * 64.0f, 0.0f, 65535.0f)));
                        atomicAdd(ref lightCells.Items[baseIdx + 6u], u32(clamp(lightRgb.b * 64.0f, 0.0f, 65535.0f)));
                        atomicMax(ref lightCells.Items[baseIdx + 7u], u32(clamp(lightRadius * 256.0f, 0.0f, 65535.0f)));
                        atomicMax(ref lightCells.Items[baseIdx + 8u], u32(clamp(pType.LightParams.z * 256.0f, 1.0f, 65535.0f)));
                    }
                }
            }
        }
    }
}
