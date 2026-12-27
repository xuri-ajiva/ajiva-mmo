using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Integrates all particle slots, collides active particles against the scene depth buffer, evaluates per-particle
/// lighting (sun with shadow, sky, clustered point lights) and volumetric fog, emits GPU sub-spawn requests, and
/// compacts live particle indices for <see cref="ParticleRenderShader"/>.
/// </summary>
[GenerateShader]
[WgslImport(typeof(SceneUniform))]
[WgslImport(typeof(LightData))]
[WgslImport(typeof(LightsBuffer))]
[WgslImport(typeof(ClusterLights))]
[WgslImport(typeof(ShadowUniforms))]
[WgslImport(typeof(SkyAverage))]
[WgslImport(typeof(FogUniforms))]
[WgslImport(typeof(Particle))]
[WgslImport(typeof(ParticlesBuffer))]
[WgslImport(typeof(ParticleTypeGpu))]
[WgslImport(typeof(ParticleTypesBuffer))]
[WgslImport(typeof(ParticleSubRequest))]
[WgslImport(typeof(ParticleSubRequestsBuffer))]
[WgslImport(typeof(ParticleStirImpulse))]
[WgslImport(typeof(ParticleStirsBuffer))]
[WgslImport(typeof(ParticleSimUniforms))]
[WgslImport(typeof(U32Buffer))]
[WgslImport(typeof(AtomicU32Buffer))]
[WgslImport(typeof(ShaderCommon))]
[WgslImport(typeof(ShadowCommon))]
[WgslImport(typeof(FogCommon))]
[WgslImport(typeof(ParticleCommon))]
public partial class ParticleSimulateShader
{
    [Group(0), BindingMode(BindingType.Uniform)]
    private ParticleSimUniforms ub;

    [Group(0), BindingMode(BindingType.Storage)]
    private ParticlesBuffer particles;

    [Group(0), BindingMode(BindingType.Storage)]
    private U32Buffer deadList;

    [Group(0), BindingMode(BindingType.Storage)]
    private U32Buffer aliveList;

    [Group(0), BindingMode(BindingType.Storage)]
    private AtomicU32Buffer counters;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ParticleTypesBuffer types;

    [Group(0), BindingMode(BindingType.Storage)]
    private ParticleSubRequestsBuffer requests;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ParticleStirsBuffer stirs;

    // Scene depth, lighting, shadows, and volumetric fog (group 1).
    [Group(1), BindingMode(BindingType.Uniform)]
    private SceneUniform ubScene;

    [Group(1)] private readonly texture_depth_2d uDepth = null!;

    [Group(1), BindingMode(BindingType.ReadOnlyStorage)]
    private LightsBuffer lightsBuffer;

    [Group(1), BindingMode(BindingType.ReadOnlyStorage)]
    private ClusterLights clusterLights;

    [Group(1), BindingMode(BindingType.Uniform)]
    private ShadowUniforms ubShadow;

    [Group(1)] private readonly texture_depth_2d_array uShadowMap = null!;

    [Group(1), BindingMode(BindingType.Comparison)]
    private readonly sampler_comparison uShadowSampler = null!;

    [Group(1)] private readonly texture_2d_array<f32> uGlassMap = null!;

    [Group(1), BindingMode(BindingType.Filtering)]
    private readonly sampler uGlassSampler = null!;

    [Group(1), BindingMode(BindingType.Uniform)]
    private SkyAverage ubSky;

    [Group(1), BindingMode(BindingType.Uniform)]
    private FogUniforms ubFog;

    [Group(1)] private readonly texture_3d<f32> uFog = null!;

    [Group(1), BindingMode(BindingType.Filtering)]
    private readonly sampler uFogSampler = null!;

    private vec3 ReconstructWorldPos(ivec2 pixel, f32 depthNdc)
    {
        var uv = (vec2f(pixel) + 0.5f) / vec2(f32(ub.DepthWidth), f32(ub.DepthHeight));
        var ndc = vec2(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f);
        var world = ub.InvViewProjection * vec4(ndc, depthNdc, 1.0f);
        return world.xyz / max(abs(world.w), 1e-6f);
    }

    /// <summary>Rebuilds the world-space surface normal from neighbouring depth texels using smallest-step differences.</summary>
    private vec3 ReconstructDepthNormal(ivec2 pixel, f32 centerDepth, vec3 centerWorld)
    {
        var maxCoord = vec2i(i32(ub.DepthWidth) - 1, i32(ub.DepthHeight) - 1);
        var pxR = clamp(pixel + vec2i(1, 0), vec2i(0), maxCoord);
        var pxL = clamp(pixel + vec2i(-1, 0), vec2i(0), maxCoord);
        var pxD = clamp(pixel + vec2i(0, 1), vec2i(0), maxCoord);
        var pxU = clamp(pixel + vec2i(0, -1), vec2i(0), maxCoord);

        var dR = textureLoad(uDepth, pxR, 0);
        var dL = textureLoad(uDepth, pxL, 0);
        var dD = textureLoad(uDepth, pxD, 0);
        var dU = textureLoad(uDepth, pxU, 0);

        var dx = vec3(1.0f, 0.0f, 0.0f);
        if (abs(dR - centerDepth) < abs(dL - centerDepth) && dR > 0.0f)
        {
            dx = ReconstructWorldPos(pxR, dR) - centerWorld;
        }
        else if (dL > 0.0f)
        {
            dx = centerWorld - ReconstructWorldPos(pxL, dL);
        }

        var dy = vec3(0.0f, -1.0f, 0.0f);
        if (abs(dD - centerDepth) < abs(dU - centerDepth) && dD > 0.0f)
        {
            dy = ReconstructWorldPos(pxD, dD) - centerWorld;
        }
        else if (dU > 0.0f)
        {
            dy = centerWorld - ReconstructWorldPos(pxU, dU);
        }

        var n = cross(dy, dx);
        var lenSq = dot(n, n);
        if (lenSq < 1e-10f)
        {
            return vec3(0.0f, 1.0f, 0.0f);
        }

        n = n * inverseSqrt(lenSq);
        if (dot(n, ubScene.CameraPosition - centerWorld) < 0.0f)
        {
            n = -n;
        }

        return n;
    }

    private vec3 SunVisibilityAt(vec3 position, f32 viewDepth)
    {
        var count = ubShadow.CascadeCount;
        if (ubShadow.Enabled == 0u || count == 0u || viewDepth >= ubShadow.SplitFar.w)
        {
            return vec3(1.0f);
        }

        var cascade = min(u32(step(ubShadow.SplitFar.x, viewDepth) + step(ubShadow.SplitFar.y, viewDepth) +
                              step(ubShadow.SplitFar.z, viewDepth)), count - 1u);
        var clip = ShadowCommon.CascadeMatrix(ubShadow, cascade) * vec4(position, 1.0f);
        var uv = clip.xy * vec2(0.5f, -0.5f) + 0.5f;
        var depth = min(clip.z, 1.0f);
        var lit = vec3(textureSampleCompareLevel(uShadowMap, uShadowSampler, uv, cascade, depth));
        if ((ubShadow.GlassCascades & (1u << (i32)cascade)) != 0u)
        {
            var glass = textureSampleLevel(uGlassMap, uGlassSampler, uv, cascade, 0.0f);
            if (glass.a > 1.0f - depth)
            {
                lit = lit * glass.rgb;
            }
        }

        return lit;
    }

    private void EnqueueSubSpawn(vec3 pos, vec3 dir, u32 subType, u32 subCount, f32 speed, f32 spread, f32 randomHue,
        u32 seed)
    {
        if (subType != 0xFFFFFFFFu && subCount > 0u)
        {
            var idx = atomicAdd(ref counters.Items[ub.RequestCountWriteIndex], 1u);
            if (idx < ub.MaxRequests)
            {
                requests.Items[ub.RequestWriteOffset + idx] = new ParticleSubRequest(
                    pos,
                    subType,
                    dir,
                    min(subCount, 64u),
                    speed,
                    spread,
                    randomHue,
                    seed
                );
            }
        }
    }

    [ComputeShader]
    [WorkgroupSize(64)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        var slot = id.x;
        if (slot < ub.MaxParticles)
        {
            var p = particles.Items[slot];
            if (p.Lifetime > 0.0f)
            {
                var pos = p.Position;
                var age = p.Age;
                var vel = p.Velocity;
                var lifetime = p.Lifetime;
                var origin = p.Origin;
                var seed = p.Seed;
                var tint = p.ColorTint;
                var rotation = p.Rotation;
                var spin = p.Spin;
                var size = p.Size;
                var typeIdx = p.TypeAndFlags & 255u;
                var resting = (p.TypeAndFlags & 256u) != 0u;
                var bounces = p.TypeAndFlags >> 16;
                var ambientLight = p.AmbientLight;
                var trailTimer = p.TrailTimer;
                var sunLight = p.SunLight;
                var fog = p.Fog;
                var pType = types.Items[typeIdx];
                var dt = ub.DeltaTime;
                var alive = true;

                age = age + dt;
                if (age >= lifetime)
                {
                    if (pType.DeathSubType != 0xFFFFFFFFu && pType.DeathSubCount > 0u)
                    {
                        EnqueueSubSpawn(pos, vec3(0.0f, 1.0f, 0.0f), pType.DeathSubType, pType.DeathSubCount,
                            pType.DeathSubSpeed, pType.DeathSubSpread, pType.DeathSubRandomHue,
                            ParticleCommon.PcgHash(seed ^ ub.FrameSeed ^ 0x517CC1B7u));
                    }

                    alive = false;
                }

                if (alive)
                {
                    var t = clamp(age / max(lifetime, 1e-4f), 0.0f, 1.0f);
                    var startSize = pType.SizeAndShape.x;
                    var endSize = pType.SizeAndShape.y;
                    var sizeScale = 1.0f;
                    if (startSize > 1e-5f)
                    {
                        sizeScale = size / max(mix(startSize, endSize, clamp((age - dt) / max(lifetime, 1e-4f), 0.0f, 1.0f)), 1e-5f);
                    }

                    size = mix(startSize, endSize, t) * sizeScale;

                    // Check stir impulses (can wake resting debris fields).
                    for (var si = 0u; si < ub.StirCount; si++)
                    {
                        var stir = stirs.Items[si];
                        var diff = pos - stir.Position;
                        var distSq = dot(diff, diff);
                        if (distSq < stir.Radius * stir.Radius)
                        {
                            var dist = sqrt(max(distSq, 1e-6f));
                            var falloff = 1.0f - dist / max(stir.Radius, 1e-4f);
                            var radial = diff / dist;
                            vel = vel + (stir.Impulse + radial * stir.RadialPush) * falloff;
                            resting = false;
                        }
                    }

                    if (dt > 0.0f && !resting)
                    {
                        var accel = ub.Gravity * pType.Physics.x;
                        accel = accel + (ub.Wind - vel) * (pType.Forces.x * 0.5f);

                        if (pType.Forces.y > 0.0f)
                        {
                            var freq = max(pType.Forces.z, 0.1f);
                            accel = accel + ParticleCommon.Turbulence(pos * freq + vec3(f32(seed & 255u) * 0.07f), ub.Time) *
                                            pType.Forces.y;
                        }

                        if (abs(pType.Forces.w) > 1e-4f)
                        {
                            // Swirl around vertical axis through particle origin, with gentle inward pull.
                            var rel = pos - origin;
                            var horiz = vec3(rel.x, 0.0f, rel.z);
                            var rLen = length(horiz);
                            if (rLen > 0.05f)
                            {
                                var tangent = vec3(-horiz.z, 0.0f, horiz.x) / rLen;
                                var inward = -horiz / rLen;
                                accel = accel + tangent * pType.Forces.w + inward * (abs(pType.Forces.w) * 0.35f);
                            }
                        }

                        // Semi-implicit Euler with exponential drag.
                        vel = vel + accel * dt;
                        var drag = max(pType.Physics.y, 0.0f);
                        if (drag > 0.0f)
                        {
                            vel = vel * exp(-drag * dt);
                        }

                        var prevPos = pos;
                        var nextPos = prevPos + vel * dt;
                        rotation = rotation + spin * dt;

                        // Depth-buffer world collision (screen-space ray march along this step).
                        var collideEnabled = (ub.Flags & 1u) != 0u && (ub.Flags & 2u) != 0u && (pType.Flags & 1u) != 0u;
                        if (collideEnabled && ub.DepthWidth > 1u && ub.DepthHeight > 1u)
                        {
                            var stepVec = nextPos - prevPos;
                            var stepLen = length(stepVec);
                            var steps = u32(clamp(ceil(stepLen * 6.0f), 1.0f, 8.0f));
                            var hit = false;
                            var hitWorld = nextPos;
                            var hitNormal = vec3(0.0f, 1.0f, 0.0f);

                            for (var s = 1u; s <= steps && !hit; s++)
                            {
                                var samplePos = mix(prevPos, nextPos, f32(s) / f32(steps));
                                var clip = ub.ViewProjection * vec4(samplePos, 1.0f);
                                if (clip.w <= 0.05f)
                                {
                                    continue;
                                }

                                var ndc = clip.xy / clip.w;
                                if (abs(ndc.x) > 1.0f || abs(ndc.y) > 1.0f)
                                {
                                    continue;
                                }

                                var uv = vec2(ndc.x * 0.5f + 0.5f, 0.5f - ndc.y * 0.5f);
                                var pixel = clamp(vec2i(floor(uv * vec2(f32(ub.DepthWidth), f32(ub.DepthHeight)))),
                                    vec2i(0), vec2i(i32(ub.DepthWidth) - 1, i32(ub.DepthHeight) - 1));
                                var sceneDepthNdc = textureLoad(uDepth, pixel, 0);
                                if (sceneDepthNdc <= 0.0f)
                                {
                                    continue;
                                }

                                var sceneViewDepth = ub.DepthScale / (sceneDepthNdc + ub.DepthOffset);
                                var penetration = clip.w - sceneViewDepth;
                                var thickness = max(0.35f, stepLen * 1.5f + size * 0.5f);
                                if (penetration > 0.0f && penetration < thickness)
                                {
                                    hitWorld = ReconstructWorldPos(pixel, sceneDepthNdc);
                                    hitNormal = ReconstructDepthNormal(pixel, sceneDepthNdc, hitWorld);
                                    if (dot(vel, hitNormal) < 0.0f)
                                    {
                                        hit = true;
                                    }
                                }
                            }

                            if (hit)
                            {
                                bounces = min(bounces + 1u, 65535u);
                                if (pType.CollideSubType != 0xFFFFFFFFu && pType.CollideSubCount > 0u)
                                {
                                    var refl = reflect(normalize(vel + vec3(1e-5f)), hitNormal);
                                    EnqueueSubSpawn(hitWorld + hitNormal * 0.03f, normalize(refl + hitNormal * 0.5f),
                                        pType.CollideSubType, pType.CollideSubCount, pType.CollideSubSpeed, pType.CollideSubSpread,
                                        pType.CollideSubRandomHue,
                                        ParticleCommon.PcgHash(seed ^ ub.FrameSeed ^ (bounces * 1664525u)));
                                }

                                if ((pType.Flags & 2u) != 0u) // dieOnCollide
                                {
                                    alive = false;
                                }
                                else
                                {
                                    var vDotN = dot(vel, hitNormal);
                                    var vNormal = hitNormal * vDotN;
                                    var vTangent = vel - vNormal;
                                    var bounce = clamp(pType.Physics.z, 0.0f, 1.0f);
                                    var friction = clamp(pType.Physics.w, 0.0f, 1.0f);
                                    vel = vTangent * (1.0f - friction) - vNormal * bounce;
                                    spin = spin * (1.0f - friction * 0.6f);
                                    nextPos = hitWorld + hitNormal * (size * 0.25f + 0.02f);

                                    if ((pType.Flags & 4u) != 0u && length(vel) < pType.RestSpeed && hitNormal.y > 0.35f)
                                    {
                                        resting = true;
                                        vel = vec3(0.0f);
                                        spin = 0.0f;
                                    }
                                }
                            }
                        }

                        if (alive)
                        {
                            pos = nextPos;

                            // Trail sub-emitter.
                            if (pType.TrailSubType != 0xFFFFFFFFu && pType.TrailInterval > 0.0f)
                            {
                                trailTimer = trailTimer + dt;
                                if (trailTimer >= pType.TrailInterval)
                                {
                                    trailTimer = trailTimer - pType.TrailInterval;
                                    var trailDir = -normalize(vel + vec3(0.0f, 1e-4f, 0.0f));
                                    EnqueueSubSpawn(pos, trailDir, pType.TrailSubType, 1u, 0.5f, 0.4f, 0.0f,
                                        ParticleCommon.PcgHash(seed ^ ub.FrameSeed ^ u32(age * 1000.0f)));
                                }
                            }
                        }
                    }
                }

                if (!alive)
                {
                    particles.Items[slot] = new Particle(
                        pos, age, vel, 0.0f, origin, seed, tint, rotation, spin, size,
                        p.TypeAndFlags, ambientLight, trailTimer, sunLight, 0.0f, fog);
                    var deadSlot = atomicAdd(ref counters.Items[4], 1u);
                    if (deadSlot < ub.MaxParticles)
                    {
                        deadList.Items[deadSlot] = slot;
                    }
                }
                else
                {
                    // Per-particle lighting and volumetric fog (evaluated once per particle, not per pixel).
                    var clipPos = ub.ViewProjection * vec4(pos, 1.0f);
                    var viewDepth = clipPos.w;
                    var inFront = viewDepth > 0.05f;
                    var ndcPos = vec2(0.0f);
                    if (inFront)
                    {
                        ndcPos = clipPos.xy / viewDepth;
                    }

                    if ((pType.Flags & 16u) != 0u) // litByScene
                    {
                        var ambient = ubSky.Light.rgb + ubScene.AmbientColor;
                        var sunVis = vec3(1.0f);
                        if (inFront)
                        {
                            sunVis = SunVisibilityAt(pos, viewDepth);
                            var screenUv = vec2(ndcPos.x * 0.5f + 0.5f, 0.5f - ndcPos.y * 0.5f);
                            if (screenUv.x >= 0.0f && screenUv.x <= 1.0f && screenUv.y >= 0.0f && screenUv.y <= 1.0f &&
                                ubScene.LightCount > 0u)
                            {
                                var wordCount = (ubScene.LightCount + 31u) / 32u;
                                var groupCount = (wordCount + 31u) / 32u;
                                var start = ShaderCommon.ClusterIndex(screenUv, viewDepth, ubScene.ClusterCounts,
                                    ubScene.SliceNear, ubScene.SliceFar) * (groupCount + wordCount);
                                for (var group = 0u; group < groupCount; group++)
                                {
                                    for (var words = clusterLights.Entries[start + group]; words != 0u; words = words & (words - 1u))
                                    {
                                        var word = group * 32u + firstTrailingBit(words);
                                        for (var bits = clusterLights.Entries[start + groupCount + word]; bits != 0u; bits = bits & (bits - 1u))
                                        {
                                            var lightIndex = word * 32u + firstTrailingBit(bits);
                                            var light = lightsBuffer.Lights[lightIndex];
                                            if (light.Type == 0u)
                                            {
                                                continue;
                                            }

                                            var toLight = light.Position - pos;
                                            var distSq = dot(toLight, toLight);
                                            if (distSq >= light.Radius * light.Radius)
                                            {
                                                continue;
                                            }

                                            var falloff = pow(max(0.0f, 1.0f - pow(sqrt(distSq) / light.Radius, 4.0f)), 2.0f);
                                            ambient = ambient + light.Color * (falloff * ShaderCommon.ConeShare(light.Cone, normalize(toLight)) / max(distSq, 0.04f) * 0.318309886f);
                                        }
                                    }
                                }
                            }
                        }

                        ambientLight = ambient;
                        sunLight = ub.SunColor * sunVis;
                    }
                    else
                    {
                        ambientLight = vec3(1.0f);
                        sunLight = vec3(0.0f);
                    }

                    if ((pType.Flags & 32u) != 0u && ubFog.Distance > 0.0f && inFront) // useFog
                    {
                        fog = FogCommon.FogUpTo(ubFog, uFog, uFogSampler, ubSky.Light.rgb, clamp(ndcPos, vec2(-1.0f), vec2(1.0f)),
                            viewDepth);
                    }
                    else
                    {
                        fog = vec4(0.0f, 0.0f, 0.0f, 1.0f);
                    }

                    var restingBit = select(0u, 256u, resting);
                    var packed = (typeIdx & 255u) | restingBit | (bounces << 16);
                    particles.Items[slot] = new Particle(
                        pos, age, vel, lifetime, origin, seed, tint, rotation, spin, size,
                        packed, ambientLight, trailTimer, sunLight, 0.0f, fog);

                    // Frustum cull before appending to the split draw lists (soft in [0..Max), solid in [Max..2*Max)).
                    if (inFront && abs(ndcPos.x) < 1.35f && abs(ndcPos.y) < 1.35f)
                    {
                        if (pType.Shape >= 2u)
                        {
                            var solidIdx = atomicAdd(ref counters.Items[9], 1u);
                            if (solidIdx < ub.MaxParticles)
                            {
                                aliveList.Items[ub.MaxParticles + solidIdx] = slot;
                            }
                        }
                        else
                        {
                            var aliveIdx = atomicAdd(ref counters.Items[1], 1u);
                            if (aliveIdx < ub.MaxParticles)
                            {
                                aliveList.Items[aliveIdx] = slot;
                            }
                        }
                    }
                }
            }
        }
    }
}
