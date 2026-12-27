using System.Numerics;
using Engine.Client.Renderer.Wgsl;
using GlmSharp;

namespace Engine.Client.Renderer.Particles;

/// <summary>Procedural quad shape rendered by <see cref="ParticleRenderShader"/>.</summary>
public enum ParticleShape : u32
{
    Soft = 0,
    Streak = 1,
    Leaf = 2,
    Chunk = 3,
}

/// <summary>Volume shape sampled by <see cref="ParticleEmitShader"/> when spawning CPU batches.</summary>
public enum EmitterShape : u32
{
    Point = 0,
    Sphere = 1,
    Box = 2,
    Disc = 3,
    Line = 4,
}

/// <summary>GPU sub-spawn rule triggered on collision or death.</summary>
public readonly record struct ParticleSubSpawn(
    i32 TypeIndex = -1,
    u32 Count = 0,
    f32 Speed = 2f,
    f32 Spread = 1.2f,
    f32 RandomHue = 0f);

/// <summary>Appearance, physics, collision, and sub-spawn behavior of one particle type.</summary>
/// <param name="NearFade">Metres from the camera within which they fade out, for small ones that would look huge there.</param>
public sealed record ParticleType(
    Vector4 ColorStart,
    Vector4 ColorEnd,
    Vector3 EmissiveStart = default,
    Vector3 EmissiveEnd = default,
    f32 FadeIn = 0.08f,
    f32 FadeOut = 0.25f,
    f32 SizeStart = 0.2f,
    f32 SizeEnd = 0.2f,
    f32 GravityScale = 1f,
    f32 Drag = 0.2f,
    f32 Bounce = 0.4f,
    f32 Friction = 0.35f,
    f32 WindInfluence = 0.2f,
    f32 TurbulenceStrength = 0f,
    f32 TurbulenceFrequency = 0.6f,
    f32 VortexStrength = 0f,
    f32 Stretch = 0f,
    f32 Softness = 0.25f,
    f32 RestSpeed = 0.45f,
    f32 LifeMin = 1f,
    f32 LifeMax = 2f,
    f32 SpinMin = -2f,
    f32 SpinMax = 2f,
    ParticleShape Shape = ParticleShape.Soft,
    bool CollideWithDepth = true,
    bool DieOnCollide = false,
    bool RestOnCollide = false,
    bool AlignToVelocity = false,
    bool LitByScene = true,
    bool UseFog = true,
    ParticleSubSpawn OnCollide = default,
    ParticleSubSpawn OnDeath = default,
    i32 TrailTypeIndex = -1,
    f32 TrailInterval = 0f,
    f32 LightRadius = 0f,
    f32 LightIntensity = 0f,
    f32 LightMaxEnergy = 18f,
    f32 NearFade = 0f)
{
    internal ParticleTypeGpu ToGpu()
    {
        u32 flags = 0;
        if (CollideWithDepth) flags |= 1u << 0;
        if (DieOnCollide) flags |= 1u << 1;
        if (RestOnCollide) flags |= 1u << 2;
        if (AlignToVelocity) flags |= 1u << 3;
        if (LitByScene) flags |= 1u << 4;
        if (UseFog) flags |= 1u << 5;

        return new ParticleTypeGpu
        {
            ColorStart = new vec4(ColorStart.X, ColorStart.Y, ColorStart.Z, ColorStart.W),
            ColorEnd = new vec4(ColorEnd.X, ColorEnd.Y, ColorEnd.Z, ColorEnd.W),
            EmissiveStart = new vec4(EmissiveStart.X, EmissiveStart.Y, EmissiveStart.Z, Math.Clamp(FadeIn, 0f, 1f)),
            EmissiveEnd = new vec4(EmissiveEnd.X, EmissiveEnd.Y, EmissiveEnd.Z, Math.Clamp(FadeOut, 0f, 1f)),
            Physics = new vec4(GravityScale, Drag, Bounce, Friction),
            Forces = new vec4(WindInfluence, TurbulenceStrength, TurbulenceFrequency, VortexStrength),
            SizeAndShape = new vec4(SizeStart, SizeEnd, Stretch, Softness),
            SpawnDefaults = new vec4(LifeMin, LifeMax, SpinMin, SpinMax),
            Shape = (u32)Shape,
            Flags = flags,
            CollideSubType = OnCollide.TypeIndex >= 0 ? (u32)OnCollide.TypeIndex : u32.MaxValue,
            CollideSubCount = Math.Min(OnCollide.Count, 64u),
            CollideSubSpeed = OnCollide.Speed,
            CollideSubSpread = OnCollide.Spread,
            DeathSubType = OnDeath.TypeIndex >= 0 ? (u32)OnDeath.TypeIndex : u32.MaxValue,
            DeathSubCount = Math.Min(OnDeath.Count, 64u),
            DeathSubSpeed = OnDeath.Speed,
            DeathSubSpread = OnDeath.Spread,
            TrailSubType = TrailTypeIndex >= 0 ? (u32)TrailTypeIndex : u32.MaxValue,
            TrailInterval = TrailInterval,
            CollideSubRandomHue = OnCollide.RandomHue,
            DeathSubRandomHue = OnDeath.RandomHue,
            RestSpeed = RestSpeed,
            LightParams = new vec4(Math.Max(LightRadius, 0f), Math.Max(LightIntensity, 0f), Math.Max(LightMaxEnergy, 0.5f), Math.Max(NearFade, 0f)),
        };
    }
}
