using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment

/// <summary>One simulated GPU particle (128 bytes, 16-byte aligned).</summary>
[GenerateWgsl]
public partial struct Particle(
    vec3 position,
    f32 age,
    vec3 velocity,
    // <= 0 means dead.
    f32 lifetime,
    // World origin for vortex/swirl motion.
    vec3 origin,
    u32 seed,
    // Per-particle rgb tint and opacity multiplier.
    vec4 colorTint,
    f32 rotation,
    f32 spin,
    f32 size,
    // Bits 0..7: type index, bit 8: resting flag, bits 16..31: bounce count.
    u32 typeAndFlags,
    // Incoming sky + ambient + clustered point lights evaluated in compute.
    vec3 ambientLight,
    f32 trailTimer,
    // Incoming directional sun light (with shadow tint) evaluated in compute.
    vec3 sunLight,
    f32 pad0,
    // Volumetric fog up to the particle: rgb = inscatter, a = transmittance.
    vec4 fog
);

[GenerateWgsl]
public partial struct ParticlesBuffer(
    Particle[] items
);

/// <summary>GPU parameters for one particle type (192 bytes, 16-byte aligned).</summary>
[GenerateWgsl]
public partial struct ParticleTypeGpu(
    vec4 colorStart,
    vec4 colorEnd,
    // rgb = linear HDR emissive, a = fade-in fraction [0..1].
    vec4 emissiveStart,
    // rgb = linear HDR emissive, a = fade-out fraction [0..1].
    vec4 emissiveEnd,
    // x = gravityScale, y = drag, z = bounce, w = friction.
    vec4 physics,
    // x = windInfluence, y = turbulenceStrength, z = turbulenceFreq, w = vortexStrength.
    vec4 forces,
    // x = sizeStart, y = sizeEnd, z = stretchFactor, w = softness.
    vec4 sizeAndShape,
    // x = lifeMin, y = lifeMax, z = spinMin, w = spinMax.
    vec4 spawnDefaults,
    // 0 = Soft, 1 = Streak, 2 = Leaf, 3 = Chunk.
    u32 shape,
    // bit 0: collideDepth, bit 1: dieOnCollide, bit 2: restOnCollide, bit 3: alignVelocity, bit 4: litByScene, bit 5: useFog.
    u32 flags,
    // 0xFFFFFFFF = none.
    u32 collideSubType,
    u32 collideSubCount,
    f32 collideSubSpeed,
    f32 collideSubSpread,
    // 0xFFFFFFFF = none.
    u32 deathSubType,
    u32 deathSubCount,
    f32 deathSubSpeed,
    f32 deathSubSpread,
    // 0xFFFFFFFF = none.
    u32 trailSubType,
    f32 trailInterval,
    f32 collideSubRandomHue,
    f32 deathSubRandomHue,
    f32 restSpeed,
    f32 pad0,
    // x = lightRadius (<= 0 disables), y = lightIntensity, z = lightMaxEnergy per cluster,
    // w = metres from the camera within which it fades out.
    vec4 lightParams
);

[GenerateWgsl]
public partial struct ParticleTypesBuffer(
    ParticleTypeGpu[] items
);

/// <summary>One CPU-queued spawn batch for <see cref="ParticleEmitShader"/> (112 bytes).</summary>
[GenerateWgsl]
public partial struct ParticleEmitBatch(
    vec3 position,
    u32 firstThread,
    vec3 direction,
    u32 count,
    vec3 shapeSize,
    // 0 = Point, 1 = Sphere, 2 = Box, 3 = Disc, 4 = Line.
    u32 shape,
    vec4 colorTint,
    vec3 originOffset,
    u32 typeIndex,
    f32 speedMin,
    f32 speedMax,
    f32 spreadAngle,
    f32 sizeScale,
    f32 lifeScale,
    f32 randomHue,
    u32 seed,
    u32 pad0
);

[GenerateWgsl]
public partial struct ParticleEmitBatchesBuffer(
    ParticleEmitBatch[] items
);

/// <summary>GPU-generated sub-spawn request (on collide, death, or trail; 48 bytes).</summary>
[GenerateWgsl]
public partial struct ParticleSubRequest(
    vec3 position,
    u32 typeIndex,
    vec3 direction,
    u32 count,
    f32 speed,
    f32 spread,
    f32 randomHue,
    u32 seed
);

[GenerateWgsl]
public partial struct ParticleSubRequestsBuffer(
    ParticleSubRequest[] items
);

/// <summary>Local impulse applied to particles (for P8c debris-field stirring; 32 bytes).</summary>
[GenerateWgsl]
public partial struct ParticleStirImpulse(
    vec3 position,
    f32 radius,
    vec3 impulse,
    f32 radialPush
);

[GenerateWgsl]
public partial struct ParticleStirsBuffer(
    ParticleStirImpulse[] items
);

/// <summary>Uniforms for <see cref="ParticleEmitShader"/> (32 bytes).</summary>
[GenerateWgsl]
public partial struct ParticleEmitUniforms(
    // 0 = CPU batches, 1 = GPU sub-spawn requests.
    u32 mode,
    u32 batchCount,
    u32 totalThreads,
    u32 maxParticles,
    u32 requestReadOffset,
    u32 requestCountIndex,
    u32 maxRequests,
    u32 frameSeed
);

/// <summary>Uniforms for <see cref="ParticleSimulateShader"/> and <see cref="ParticleRenderShader"/> (240 bytes).</summary>
[GenerateWgsl]
public partial struct ParticleSimUniforms(
    mat4 viewProjection,
    mat4 invViewProjection,
    vec3 gravity,
    f32 deltaTime,
    vec3 wind,
    f32 time,
    vec3 cameraRight,
    u32 maxParticles,
    vec3 cameraUp,
    // bit 0: collisionEnabled, bit 1: hasValidDepth.
    u32 flags,
    vec3 toSun,
    // viewDepth = depthScale / (depthNdc + depthOffset).
    f32 depthScale,
    vec3 sunColor,
    f32 depthOffset,
    u32 depthWidth,
    u32 depthHeight,
    u32 requestWriteOffset,
    u32 maxRequests,
    u32 stirCount,
    u32 requestCountWriteIndex,
    u32 frameSeed,
    u32 pad0
);

/// <summary>Shared PRNG, basis, color, and noise helpers for particle shaders.</summary>
[GenerateWgsl]
public static partial class ParticleCommon
{
    public static u32 PcgHash(u32 input)
    {
        var x = input * 747796405u + 2891336453u;
        x = (x ^ (x >> 16)) * 2246822519u;
        x = (x ^ (x >> 13)) * 3266489917u;
        return x ^ (x >> 16);
    }

    public static f32 Rand01(u32 seed)
    {
        return f32(PcgHash(seed) & 0x00FFFFFFu) / 16777216.0f;
    }

    public static vec3 Rand3(u32 seed)
    {
        return vec3(Rand01(seed), Rand01(seed + 1013904223u), Rand01(seed + 2246822519u));
    }

    /// <summary>Converts a hue in [0, 1] to a vibrant linear RGB color.</summary>
    public static vec3 HueToRgb(f32 hue)
    {
        var h = fract(hue) * 6.0f;
        var rgb = clamp(vec3(abs(h - 3.0f) - 1.0f, 2.0f - abs(h - 2.0f), 2.0f - abs(h - 4.0f)), vec3(0.0f), vec3(1.0f));
        return rgb * rgb;
    }

    /// <summary>Samples a unit direction inside a cone around <paramref name="axis"/> with half-angle <paramref name="halfAngle"/>.</summary>
    public static vec3 SampleCone(vec3 axis, f32 halfAngle, vec2 u)
    {
        var dir = axis;
        var lenSq = dot(dir, dir);
        if (lenSq < 1e-6f)
        {
            dir = vec3(0.0f, 1.0f, 0.0f);
        }
        else
        {
            dir = dir * inverseSqrt(lenSq);
        }

        var up = vec3(0.0f, 1.0f, 0.0f);
        if (abs(dir.y) > 0.99f)
        {
            up = vec3(1.0f, 0.0f, 0.0f);
        }

        var tangent = normalize(cross(up, dir));
        var bitangent = cross(dir, tangent);
        var cosMax = cos(clamp(halfAngle, 0.0f, 3.14159265f));
        var cosTheta = mix(cosMax, 1.0f, u.x);
        var sinTheta = sqrt(max(0.0f, 1.0f - cosTheta * cosTheta));
        var phi = 6.283185307f * u.y;
        return normalize(tangent * (cos(phi) * sinTheta) + bitangent * (sin(phi) * sinTheta) + dir * cosTheta);
    }

    /// <summary>Cheap smooth 3D curl-like turbulence vector in [-1, 1]^3.</summary>
    public static vec3 Turbulence(vec3 p, f32 time)
    {
        var q = p + vec3(time * 0.7f, time * 0.4f, -time * 0.5f);
        var a = vec3(
            sin(q.y * 1.7f + cos(q.z * 1.3f)),
            sin(q.z * 1.9f + cos(q.x * 1.1f)),
            sin(q.x * 1.5f + cos(q.y * 1.4f)));
        var b = vec3(
            cos(q.z * 2.9f - sin(q.x * 2.3f)),
            cos(q.x * 2.7f - sin(q.y * 2.1f)),
            cos(q.y * 3.1f - sin(q.z * 2.5f)));
        return a * 0.65f + b * 0.35f;
    }
}
