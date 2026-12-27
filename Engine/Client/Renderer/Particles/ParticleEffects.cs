using System.Numerics;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Ecs;
using GlmSharp;

namespace Engine.Client.Renderer.Particles;

/// <summary>Default particle type table and effect presets (sparks, smoke, fire, magic, fountain, leaves, fireworks, explosion, laser, debris).</summary>
public static class ParticleEffects
{
    public const i32 TypeSpark = 0;
    public const i32 TypeSmoke = 1;
    public const i32 TypeFire = 2;
    public const i32 TypeMagic = 3;
    public const i32 TypeWaterDrop = 4;
    public const i32 TypeWaterSplash = 5;
    public const i32 TypeLeaf = 6;
    public const i32 TypeFireworkRocket = 7;
    public const i32 TypeFireworkTrail = 8;
    public const i32 TypeFireworkStar = 9;
    public const i32 TypeFireworkGlitter = 10;
    public const i32 TypeExplosionFlash = 11;
    public const i32 TypeExplosionFireball = 12;
    public const i32 TypeExplosionSpark = 13;
    public const i32 TypeLaserBolt = 14;
    public const i32 TypeDebrisRock = 15;
    public const i32 TypeDebrisBrick = 16;
    public const i32 TypeDebrisGlass = 17;
    public const i32 TypeDustCloud = 18;
    public const i32 TypeDebrisWhirlRock = 19;
    public const i32 TypeDebrisWhirlBrick = 20;
    public const i32 TypeDebrisWhirlGlass = 21;
    public const i32 TypeDrizzle = 22;

    /// <summary>Creates the built-in particle type table registered by default on <see cref="ParticleSystem"/>.</summary>
    public static ParticleType[] BuildDefaultTypes() =>
    [
        // 0: Spark
        new(
            ColorStart: new(0.2f, 0.1f, 0.05f, 0f),
            ColorEnd: new(0.1f, 0.05f, 0.02f, 0f),
            EmissiveStart: new(28f, 14f, 4f),
            EmissiveEnd: new(4f, 0.7f, 0.1f),
            FadeIn: 0.03f, FadeOut: 0.45f,
            SizeStart: 0.045f, SizeEnd: 0.015f,
            GravityScale: 1.15f, Drag: 0.35f, Bounce: 0.55f, Friction: 0.25f,
            WindInfluence: 0.15f, Stretch: 1.8f, Softness: 0.05f,
            LifeMin: 0.6f, LifeMax: 1.6f,
            Shape: ParticleShape.Streak,
            CollideWithDepth: true, LitByScene: false,
            LightRadius: 3.8f, LightIntensity: 0.06f, LightMaxEnergy: 16f),

        // 1: Smoke
        new(
            ColorStart: new(0.45f, 0.44f, 0.43f, 0.42f),
            ColorEnd: new(0.28f, 0.28f, 0.30f, 0.0f),
            FadeIn: 0.15f, FadeOut: 0.55f,
            SizeStart: 0.45f, SizeEnd: 2.1f,
            GravityScale: -0.14f, Drag: 0.9f, Bounce: 0.1f, Friction: 0.6f,
            WindInfluence: 0.8f, TurbulenceStrength: 1.4f, TurbulenceFrequency: 0.45f,
            Softness: 0.65f,
            LifeMin: 2.2f, LifeMax: 4.5f, SpinMin: -0.8f, SpinMax: 0.8f,
            Shape: ParticleShape.Soft,
            CollideWithDepth: true, LitByScene: true),

        // 2: Fire
        new(
            ColorStart: new(0.15f, 0.08f, 0.04f, 0.25f),
            ColorEnd: new(0.12f, 0.12f, 0.13f, 0.0f),
            EmissiveStart: new(16f, 6.5f, 1.2f),
            EmissiveEnd: new(1.2f, 0.12f, 0.02f),
            FadeIn: 0.1f, FadeOut: 0.45f,
            SizeStart: 0.35f, SizeEnd: 0.95f,
            GravityScale: -0.45f, Drag: 1.2f, Bounce: 0.05f, Friction: 0.5f,
            WindInfluence: 0.5f, TurbulenceStrength: 2.4f, TurbulenceFrequency: 1.1f,
            Softness: 0.35f,
            LifeMin: 0.5f, LifeMax: 1.15f, SpinMin: -2.5f, SpinMax: 2.5f,
            Shape: ParticleShape.Soft,
            CollideWithDepth: false, LitByScene: false,
            LightRadius: 5.5f, LightIntensity: 0.10f, LightMaxEnergy: 16f),

        // 3: Magic (swirling arcane motes)
        new(
            ColorStart: new(0.2f, 0.4f, 0.9f, 0.15f),
            ColorEnd: new(0.6f, 0.15f, 0.9f, 0f),
            EmissiveStart: new(4f, 14f, 24f),
            EmissiveEnd: new(14f, 3f, 22f),
            FadeIn: 0.15f, FadeOut: 0.35f,
            SizeStart: 0.14f, SizeEnd: 0.04f,
            GravityScale: -0.08f, Drag: 0.7f, Bounce: 0.7f, Friction: 0.1f,
            WindInfluence: 0.1f, TurbulenceStrength: 1.8f, TurbulenceFrequency: 0.9f, VortexStrength: 8f,
            Softness: 0.2f,
            LifeMin: 1.4f, LifeMax: 2.8f, SpinMin: -3f, SpinMax: 3f,
            Shape: ParticleShape.Soft,
            CollideWithDepth: true, LitByScene: false,
            LightRadius: 4.5f, LightIntensity: 0.18f, LightMaxEnergy: 14f),

        // 4: WaterDrop (fountain stream -> splashes on impact)
        new(
            ColorStart: new(0.75f, 0.88f, 0.96f, 0.65f),
            ColorEnd: new(0.85f, 0.94f, 1.0f, 0.25f),
            EmissiveStart: new(0.15f, 0.22f, 0.3f),
            EmissiveEnd: new(0.05f, 0.08f, 0.12f),
            FadeIn: 0.04f, FadeOut: 0.2f,
            SizeStart: 0.11f, SizeEnd: 0.08f,
            GravityScale: 1.0f, Drag: 0.08f, Bounce: 0.25f, Friction: 0.4f,
            WindInfluence: 0.25f, Stretch: 1.1f, Softness: 0.15f,
            LifeMin: 1.5f, LifeMax: 2.8f,
            Shape: ParticleShape.Streak,
            CollideWithDepth: true, DieOnCollide: true, LitByScene: true,
            OnCollide: new ParticleSubSpawn(TypeWaterSplash, Count: 4, Speed: 2.2f, Spread: 1.1f)),

        // 5: WaterSplash (mist droplets spawned on water impact)
        new(
            ColorStart: new(0.85f, 0.93f, 0.98f, 0.45f),
            ColorEnd: new(0.92f, 0.96f, 1.0f, 0f),
            FadeIn: 0.05f, FadeOut: 0.6f,
            SizeStart: 0.14f, SizeEnd: 0.38f,
            GravityScale: 0.7f, Drag: 1.8f, Bounce: 0.1f, Friction: 0.7f,
            WindInfluence: 0.6f, Softness: 0.3f,
            LifeMin: 0.35f, LifeMax: 0.75f,
            Shape: ParticleShape.Soft,
            CollideWithDepth: false, LitByScene: true),

        // 6: Leaf (flutters in wind/turbulence, settles and rests on ground)
        new(
            ColorStart: new(0.78f, 0.46f, 0.12f, 1.0f),
            ColorEnd: new(0.55f, 0.22f, 0.06f, 1.0f),
            FadeIn: 0.05f, FadeOut: 0.12f,
            SizeStart: 0.18f, SizeEnd: 0.18f,
            GravityScale: 0.16f, Drag: 1.35f, Bounce: 0.12f, Friction: 0.75f,
            WindInfluence: 1.4f, TurbulenceStrength: 3.2f, TurbulenceFrequency: 0.85f,
            Softness: 0.02f, RestSpeed: 0.55f,
            LifeMin: 8f, LifeMax: 16f, SpinMin: -4f, SpinMax: 4f,
            Shape: ParticleShape.Leaf,
            CollideWithDepth: true, RestOnCollide: true, LitByScene: true),

        // 7: FireworkRocket (flies up, trails sparks, bursts into colored stars on death)
        new(
            ColorStart: new(1f, 0.9f, 0.7f, 0f),
            ColorEnd: new(1f, 0.8f, 0.5f, 0f),
            EmissiveStart: new(24f, 18f, 10f),
            EmissiveEnd: new(28f, 20f, 12f),
            FadeIn: 0.02f, FadeOut: 0.05f,
            SizeStart: 0.08f, SizeEnd: 0.08f,
            GravityScale: 0.45f, Drag: 0.15f, Bounce: 0.3f, Friction: 0.2f,
            WindInfluence: 0.05f, Stretch: 1.6f, Softness: 0.05f,
            LifeMin: 0.9f, LifeMax: 1.35f,
            Shape: ParticleShape.Streak,
            CollideWithDepth: true, DieOnCollide: false, LitByScene: false,
            OnDeath: new ParticleSubSpawn(TypeFireworkStar, Count: 48, Speed: 9.5f, Spread: MathF.PI, RandomHue: 1f),
            TrailTypeIndex: TypeFireworkTrail, TrailInterval: 0.025f,
            LightRadius: 5.0f, LightIntensity: 0.14f, LightMaxEnergy: 14f),

        // 8: FireworkTrail
        new(
            ColorStart: new(0.3f, 0.25f, 0.2f, 0.2f),
            ColorEnd: new(0.2f, 0.2f, 0.2f, 0f),
            EmissiveStart: new(12f, 7f, 2.5f),
            EmissiveEnd: new(1f, 0.3f, 0.05f),
            FadeIn: 0.05f, FadeOut: 0.6f,
            SizeStart: 0.07f, SizeEnd: 0.22f,
            GravityScale: 0.15f, Drag: 1.5f, Softness: 0.15f,
            LifeMin: 0.25f, LifeMax: 0.5f,
            Shape: ParticleShape.Soft,
            CollideWithDepth: false, LitByScene: false),

        // 9: FireworkStar
        new(
            ColorStart: new(1f, 1f, 1f, 0f),
            ColorEnd: new(1f, 1f, 1f, 0f),
            EmissiveStart: new(30f, 30f, 30f),
            EmissiveEnd: new(6f, 6f, 6f),
            FadeIn: 0.02f, FadeOut: 0.4f,
            SizeStart: 0.09f, SizeEnd: 0.03f,
            GravityScale: 0.55f, Drag: 1.35f, Bounce: 0.4f, Friction: 0.2f,
            WindInfluence: 0.1f, Stretch: 2.0f, Softness: 0.05f,
            LifeMin: 1.0f, LifeMax: 1.8f,
            Shape: ParticleShape.Streak,
            CollideWithDepth: true, LitByScene: false,
            TrailTypeIndex: TypeFireworkGlitter, TrailInterval: 0.06f,
            LightRadius: 6.5f, LightIntensity: 0.12f, LightMaxEnergy: 18f),

        // 10: FireworkGlitter
        new(
            ColorStart: new(1f, 1f, 1f, 0f),
            ColorEnd: new(1f, 1f, 1f, 0f),
            EmissiveStart: new(10f, 8f, 5f),
            EmissiveEnd: new(0.5f, 0.2f, 0.05f),
            FadeIn: 0.05f, FadeOut: 0.7f,
            SizeStart: 0.05f, SizeEnd: 0.01f,
            GravityScale: 0.3f, Drag: 2.2f, Softness: 0.05f,
            LifeMin: 0.2f, LifeMax: 0.45f,
            Shape: ParticleShape.Soft,
            CollideWithDepth: false, LitByScene: false),

        // 11: ExplosionFlash
        new(
            ColorStart: new(1f, 0.9f, 0.7f, 0f),
            ColorEnd: new(1f, 0.5f, 0.2f, 0f),
            EmissiveStart: new(55f, 36f, 16f),
            EmissiveEnd: new(0f, 0f, 0f),
            FadeIn: 0.05f, FadeOut: 0.85f,
            SizeStart: 1.8f, SizeEnd: 5.5f,
            GravityScale: 0f, Drag: 4f, Softness: 0.8f,
            LifeMin: 0.15f, LifeMax: 0.28f,
            Shape: ParticleShape.Soft,
            CollideWithDepth: false, LitByScene: false,
            LightRadius: 14.0f, LightIntensity: 0.55f, LightMaxEnergy: 32f),

        // 12: ExplosionFireball
        new(
            ColorStart: new(0.25f, 0.16f, 0.12f, 0.6f),
            ColorEnd: new(0.14f, 0.14f, 0.15f, 0f),
            EmissiveStart: new(22f, 9f, 1.5f),
            EmissiveEnd: new(0.2f, 0.02f, 0f),
            FadeIn: 0.06f, FadeOut: 0.55f,
            SizeStart: 0.7f, SizeEnd: 2.8f,
            GravityScale: -0.25f, Drag: 2.2f, Bounce: 0.1f, Friction: 0.5f,
            WindInfluence: 0.4f, TurbulenceStrength: 3.5f, TurbulenceFrequency: 0.7f,
            Softness: 0.7f,
            LifeMin: 0.8f, LifeMax: 1.7f, SpinMin: -2f, SpinMax: 2f,
            Shape: ParticleShape.Soft,
            CollideWithDepth: true, LitByScene: true,
            LightRadius: 8.0f, LightIntensity: 0.12f, LightMaxEnergy: 22f),

        // 13: ExplosionSpark (fast glowing embers that spawn secondary sparks on bounce)
        new(
            ColorStart: new(0.2f, 0.1f, 0.05f, 0f),
            ColorEnd: new(0.1f, 0.05f, 0.02f, 0f),
            EmissiveStart: new(38f, 18f, 5f),
            EmissiveEnd: new(4f, 0.5f, 0.05f),
            FadeIn: 0.02f, FadeOut: 0.4f,
            SizeStart: 0.065f, SizeEnd: 0.02f,
            GravityScale: 1.2f, Drag: 0.5f, Bounce: 0.5f, Friction: 0.3f,
            Stretch: 2.2f, Softness: 0.05f,
            LifeMin: 0.7f, LifeMax: 1.8f,
            Shape: ParticleShape.Streak,
            CollideWithDepth: true, LitByScene: false,
            OnCollide: new ParticleSubSpawn(TypeSpark, Count: 3, Speed: 3.5f, Spread: 1.2f),
            LightRadius: 4.5f, LightIntensity: 0.08f, LightMaxEnergy: 16f),

        // 14: LaserBolt (densely overlapped glowing cutting rod that stops at depth and sprays sparks)
        new(
            ColorStart: new(1f, 0.92f, 0.85f, 0f),
            ColorEnd: new(1f, 0.5f, 0.25f, 0f),
            EmissiveStart: new(55f, 22f, 12f),
            EmissiveEnd: new(45f, 12f, 6f),
            FadeIn: 0.01f, FadeOut: 0.12f,
            SizeStart: 0.11f, SizeEnd: 0.09f,
            GravityScale: 0f, Drag: 0f, Bounce: 0f, Friction: 0f,
            WindInfluence: 0f, Stretch: 7.5f, Softness: 0.02f,
            LifeMin: 0.75f, LifeMax: 0.85f,
            Shape: ParticleShape.Streak,
            CollideWithDepth: true, DieOnCollide: true, LitByScene: false,
            OnCollide: new ParticleSubSpawn(TypeSpark, Count: 10, Speed: 6.5f, Spread: 1.15f),
            LightRadius: 4.8f, LightIntensity: 0.055f, LightMaxEnergy: 18f),

        // 15: DebrisRock (P8c rock chunks)
        new(
            ColorStart: new(0.42f, 0.39f, 0.35f, 1.0f),
            ColorEnd: new(0.36f, 0.34f, 0.31f, 1.0f),
            FadeIn: 0.02f, FadeOut: 0.1f,
            SizeStart: 0.22f, SizeEnd: 0.20f,
            GravityScale: 1.35f, Drag: 0.12f, Bounce: 0.32f, Friction: 0.65f,
            WindInfluence: 0.05f, Softness: 0.02f, RestSpeed: 0.65f,
            LifeMin: 6f, LifeMax: 14f, SpinMin: -6f, SpinMax: 6f,
            Shape: ParticleShape.Chunk,
            CollideWithDepth: true, RestOnCollide: true, LitByScene: true),

        // 16: DebrisBrick (P8c brick chunks)
        new(
            ColorStart: new(0.58f, 0.24f, 0.16f, 1.0f),
            ColorEnd: new(0.50f, 0.21f, 0.14f, 1.0f),
            FadeIn: 0.02f, FadeOut: 0.1f,
            SizeStart: 0.20f, SizeEnd: 0.19f,
            GravityScale: 1.35f, Drag: 0.12f, Bounce: 0.28f, Friction: 0.70f,
            WindInfluence: 0.05f, Softness: 0.02f, RestSpeed: 0.65f,
            LifeMin: 6f, LifeMax: 14f, SpinMin: -6f, SpinMax: 6f,
            Shape: ParticleShape.Chunk,
            CollideWithDepth: true, RestOnCollide: true, LitByScene: true),

        // 17: DebrisGlass (P8c glass shards)
        new(
            ColorStart: new(0.75f, 0.88f, 0.92f, 0.78f),
            ColorEnd: new(0.70f, 0.85f, 0.90f, 0.68f),
            EmissiveStart: new(0.25f, 0.35f, 0.42f),
            EmissiveEnd: new(0.1f, 0.15f, 0.2f),
            FadeIn: 0.02f, FadeOut: 0.12f,
            SizeStart: 0.16f, SizeEnd: 0.15f,
            GravityScale: 1.15f, Drag: 0.15f, Bounce: 0.45f, Friction: 0.45f,
            WindInfluence: 0.12f, Softness: 0.02f, RestSpeed: 0.55f,
            LifeMin: 6f, LifeMax: 14f, SpinMin: -8f, SpinMax: 8f,
            Shape: ParticleShape.Chunk,
            CollideWithDepth: true, RestOnCollide: true, LitByScene: true),

        // 18: DustCloud (wall collapse / impact dust)
        new(
            ColorStart: new(0.56f, 0.51f, 0.44f, 0.50f),
            ColorEnd: new(0.48f, 0.44f, 0.39f, 0.0f),
            FadeIn: 0.10f, FadeOut: 0.60f,
            SizeStart: 0.55f, SizeEnd: 2.6f,
            GravityScale: 0.08f, Drag: 1.4f, Bounce: 0.05f, Friction: 0.7f,
            WindInfluence: 0.9f, TurbulenceStrength: 1.6f, TurbulenceFrequency: 0.5f,
            Softness: 0.75f,
            LifeMin: 2.5f, LifeMax: 5.5f, SpinMin: -0.7f, SpinMax: 0.7f,
            Shape: ParticleShape.Soft,
            CollideWithDepth: true, LitByScene: true),

        // 19: DebrisWhirlRock (swirling rock chunks for P8c Whirl motion)
        new(
            ColorStart: new(0.42f, 0.39f, 0.35f, 1.0f),
            ColorEnd: new(0.36f, 0.34f, 0.31f, 1.0f),
            FadeIn: 0.05f, FadeOut: 0.15f,
            SizeStart: 0.20f, SizeEnd: 0.18f,
            GravityScale: 0.05f, Drag: 0.45f, Bounce: 0.4f, Friction: 0.3f,
            WindInfluence: 0.15f, TurbulenceStrength: 1.5f, TurbulenceFrequency: 0.6f, VortexStrength: 14f,
            Softness: 0.02f,
            LifeMin: 5f, LifeMax: 10f, SpinMin: -6f, SpinMax: 6f,
            Shape: ParticleShape.Chunk,
            CollideWithDepth: true, LitByScene: true),

        // 20: DebrisWhirlBrick
        new(
            ColorStart: new(0.58f, 0.24f, 0.16f, 1.0f),
            ColorEnd: new(0.50f, 0.21f, 0.14f, 1.0f),
            FadeIn: 0.05f, FadeOut: 0.15f,
            SizeStart: 0.18f, SizeEnd: 0.17f,
            GravityScale: 0.05f, Drag: 0.45f, Bounce: 0.4f, Friction: 0.3f,
            WindInfluence: 0.15f, TurbulenceStrength: 1.5f, TurbulenceFrequency: 0.6f, VortexStrength: 14f,
            Softness: 0.02f,
            LifeMin: 5f, LifeMax: 10f, SpinMin: -6f, SpinMax: 6f,
            Shape: ParticleShape.Chunk,
            CollideWithDepth: true, LitByScene: true),

        // 21: DebrisWhirlGlass
        new(
            ColorStart: new(0.75f, 0.88f, 0.92f, 0.78f),
            ColorEnd: new(0.70f, 0.85f, 0.90f, 0.68f),
            EmissiveStart: new(0.25f, 0.35f, 0.42f),
            EmissiveEnd: new(0.1f, 0.15f, 0.2f),
            FadeIn: 0.05f, FadeOut: 0.15f,
            SizeStart: 0.15f, SizeEnd: 0.14f,
            GravityScale: 0.05f, Drag: 0.45f, Bounce: 0.5f, Friction: 0.25f,
            WindInfluence: 0.2f, TurbulenceStrength: 1.8f, TurbulenceFrequency: 0.7f, VortexStrength: 15f,
            Softness: 0.02f,
            LifeMin: 5f, LifeMax: 10f, SpinMin: -8f, SpinMax: 8f,
            Shape: ParticleShape.Chunk,
            CollideWithDepth: true, LitByScene: true),

        // 22: Drizzle. Wider and fainter than the drops are, so that they don't fall between pixels.
        new(
            ColorStart: new(0.95f, 0.97f, 1f, 0.3f),
            ColorEnd: new(0.95f, 0.97f, 1f, 0.3f),
            FadeIn: 0.15f, FadeOut: 0.15f,
            SizeStart: 0.0038f, SizeEnd: 0.0038f,
            GravityScale: 0f, Drag: 0f, WindInfluence: 0f, TurbulenceStrength: 0.5f, TurbulenceFrequency: 0.4f,
            Stretch: 0.2f, Softness: 0.02f,
            LifeMin: 1.2f, LifeMax: 2f,
            Shape: ParticleShape.Streak,
            CollideWithDepth: true, DieOnCollide: true, NearFade: 2.5f),
    ];

    public static i32 DebrisTypeFor(DebrisKind kind, DebrisMotion motion) => (kind, motion) switch
    {
        (DebrisKind.Rock, DebrisMotion.Whirl) => TypeDebrisWhirlRock,
        (DebrisKind.Brick, DebrisMotion.Whirl) => TypeDebrisWhirlBrick,
        (DebrisKind.Glass, DebrisMotion.Whirl) => TypeDebrisWhirlGlass,
        (DebrisKind.Rock, _) => TypeDebrisRock,
        (DebrisKind.Brick, _) => TypeDebrisBrick,
        (DebrisKind.Glass, _) => TypeDebrisGlass,
        _ => TypeDebrisRock,
    };

    /// <summary>Whether an effect goes in the direction it is given, instead of always up or down.</summary>
    public static bool IsDirected(ParticleEffectKind kind) =>
        kind is ParticleEffectKind.Sparks or ParticleEffectKind.LaserBeam or ParticleEffectKind.WallDebris;

    /// <summary>Spawns an immediate burst for the given preset.</summary>
    public static void SpawnBurst(ParticleSystem system, ParticleEffectKind kind, Vector3 position, Vector3 direction,
        f32 scale = 1f)
    {
        var dir = direction.LengthSquared() > 1e-6f ? Vector3.Normalize(direction) : Vector3.UnitY;
        var s = Math.Max(scale, 0.1f);
        switch (kind)
        {
            case ParticleEffectKind.Sparks:
                system.QueueBatch(Batch(TypeSpark, position, dir, (u32)(90 * s), 4f * s, 11f * s, 0.85f, s));
                system.AddFlashLight(position, new Vector3(1.0f, 0.65f, 0.25f) * (6f * s), 5f * s, 0.18f);
                break;

            case ParticleEffectKind.Smoke:
                system.QueueBatch(Batch(TypeSmoke, position, Vector3.UnitY, (u32)(35 * s), 0.6f * s, 2.2f * s, 0.9f, s,
                    EmitterShape.Sphere, new Vector3(0.4f * s)));
                break;

            case ParticleEffectKind.Fire:
                system.QueueBatch(Batch(TypeFire, position, Vector3.UnitY, (u32)(45 * s), 1.0f * s, 3.0f * s, 0.55f, s,
                    EmitterShape.Disc, new Vector3(0.45f * s, 0.08f, 0.45f * s)));
                system.QueueBatch(Batch(TypeSmoke, position + Vector3.UnitY * (0.4f * s), Vector3.UnitY, (u32)(15 * s),
                    0.8f, 1.8f, 0.5f, s));
                break;

            case ParticleEffectKind.Magic:
                system.QueueBatch(Batch(TypeMagic, position, Vector3.UnitY, (u32)(120 * s), 1.5f * s, 4.2f * s, 1.3f, s,
                    EmitterShape.Sphere, new Vector3(0.6f * s)));
                system.AddFlashLight(position, new Vector3(0.35f, 0.7f, 1.0f) * (10f * s), 7f * s, 0.45f);
                break;

            case ParticleEffectKind.Fountain:
                system.QueueBatch(Batch(TypeWaterDrop, position, Vector3.UnitY, (u32)(120 * s), 5.5f * s, 8.5f * s,
                    0.28f, s, EmitterShape.Disc, new Vector3(0.15f * s, 0.02f, 0.15f * s)));
                break;

            case ParticleEffectKind.Leaves:
                system.QueueBatch(Batch(TypeLeaf, position + Vector3.UnitY * (2.5f * s), Vector3.UnitY, (u32)(140 * s),
                    0.3f, 1.4f, MathF.PI, s, EmitterShape.Box, new Vector3(2.8f * s, 1.0f * s, 2.8f * s),
                    randomHue: 0.15f));
                break;

            case ParticleEffectKind.Fireworks:
                system.QueueBatch(Batch(TypeFireworkRocket, position, Vector3.UnitY, (u32)Math.Max(1, (i32)(3 * s)),
                    8.5f * s, 12.5f * s, 0.25f, s, EmitterShape.Disc, new Vector3(0.6f * s, 0f, 0.6f * s)));
                break;

            case ParticleEffectKind.Explosion:
                system.QueueBatch(Batch(TypeExplosionFlash, position, Vector3.UnitY, 2, 0f, 0.5f, MathF.PI, s));
                system.QueueBatch(Batch(TypeExplosionFireball, position, Vector3.UnitY, (u32)(48 * s), 2.5f * s, 7.5f * s,
                    MathF.PI, s, EmitterShape.Sphere, new Vector3(0.45f * s)));
                system.QueueBatch(Batch(TypeSmoke, position, Vector3.UnitY, (u32)(55 * s), 1.8f * s, 5.5f * s,
                    MathF.PI, s * 1.25f, EmitterShape.Sphere, new Vector3(0.7f * s)));
                system.QueueBatch(Batch(TypeExplosionSpark, position, Vector3.UnitY, (u32)(160 * s), 6f * s, 16f * s,
                    MathF.PI, s));
                system.QueueBatch(Batch(TypeDebrisRock, position, Vector3.UnitY, (u32)(75 * s), 4.5f * s, 12f * s,
                    MathF.PI, s, EmitterShape.Sphere, new Vector3(0.5f * s)));
                system.Stir(position, Vector3.UnitY * (3f * s), 7f * s, 9f * s);
                system.AddFlashLight(position, new Vector3(1.0f, 0.6f, 0.22f) * (40f * s), 14f * s, 0.35f);
                break;

            case ParticleEffectKind.LaserBeam:
                // Densely overlapped glowing rod along dir: stops at depth and sprays impact sparks.
                system.QueueBatch(Batch(TypeLaserBolt, position, dir, (u32)(90 * s), 34f, 36f, 0.004f, s,
                    EmitterShape.Line, dir * (4.0f * s)));
                system.AddFlashLight(position + dir * 1.5f, new Vector3(1.0f, 0.45f, 0.25f) * (14f * s), 8f * s, 0.22f);
                break;

            case ParticleEffectKind.WallDebris:
                system.QueueBatch(Batch(TypeDebrisRock, position, dir, (u32)(110 * s), 1.5f * s, 7.5f * s, 1.2f, s,
                    EmitterShape.Box, new Vector3(1.5f * s, 1.2f * s, 0.5f * s)));
                system.QueueBatch(Batch(TypeDebrisBrick, position, dir, (u32)(80 * s), 1.5f * s, 7.0f * s, 1.2f, s,
                    EmitterShape.Box, new Vector3(1.5f * s, 1.2f * s, 0.5f * s)));
                system.QueueBatch(Batch(TypeDustCloud, position, Vector3.UnitY, (u32)(50 * s), 0.8f * s, 3.2f * s, 1.4f,
                    s * 1.2f, EmitterShape.Box, new Vector3(1.8f * s, 1.0f * s, 0.7f * s)));
                system.QueueBatch(Batch(TypeSpark, position, dir, (u32)(35 * s), 3f * s, 8f * s, 1.1f, s));
                break;
        }
    }

    /// <summary>Creates a continuous emitter configured for the given preset.</summary>
    public static ParticleEmitter CreateEmitter(ParticleEffectKind kind, Vector3 position, Vector3 direction,
        f32 scale = 1f)
    {
        var dir = direction.LengthSquared() > 1e-6f ? Vector3.Normalize(direction) : Vector3.UnitY;
        var s = Math.Max(scale, 0.1f);
        return kind switch
        {
            ParticleEffectKind.Sparks => new ParticleEmitter
            {
                Name = "Sparks", TypeIndex = TypeSpark, Position = position, Direction = dir,
                Rate = 120f * s, SpeedMin = 3.5f * s, SpeedMax = 9.5f * s, SpreadAngle = 0.65f, SizeScale = s,
            },
            ParticleEffectKind.Smoke => new ParticleEmitter
            {
                Name = "Smoke", TypeIndex = TypeSmoke, Position = position, Direction = Vector3.UnitY,
                Shape = EmitterShape.Disc, ShapeSize = new Vector3(0.45f * s, 0.05f, 0.45f * s),
                Rate = 24f * s, SpeedMin = 0.5f, SpeedMax = 1.6f, SpreadAngle = 0.45f, SizeScale = s,
            },
            ParticleEffectKind.Fire => new ParticleEmitter
            {
                Name = "Fire", TypeIndex = TypeFire, Position = position, Direction = Vector3.UnitY,
                Shape = EmitterShape.Disc, ShapeSize = new Vector3(0.4f * s, 0.05f, 0.4f * s),
                Rate = 70f * s, SpeedMin = 1.2f, SpeedMax = 2.8f, SpreadAngle = 0.35f, SizeScale = s,
            },
            ParticleEffectKind.Magic => new ParticleEmitter
            {
                Name = "Magic Vortex", TypeIndex = TypeMagic, Position = position, Direction = Vector3.UnitY,
                Shape = EmitterShape.Disc, ShapeSize = new Vector3(1.1f * s, 0.2f * s, 1.1f * s),
                Rate = 95f * s, SpeedMin = 0.8f, SpeedMax = 2.4f, SpreadAngle = 0.7f, SizeScale = s,
            },
            ParticleEffectKind.Fountain => new ParticleEmitter
            {
                Name = "Fountain", TypeIndex = TypeWaterDrop, Position = position, Direction = Vector3.UnitY,
                Shape = EmitterShape.Disc, ShapeSize = new Vector3(0.14f * s, 0.02f, 0.14f * s),
                Rate = 240f * s, SpeedMin = 5.5f * s, SpeedMax = 7.8f * s, SpreadAngle = 0.22f, SizeScale = s,
            },
            ParticleEffectKind.Leaves => new ParticleEmitter
            {
                Name = "Falling Leaves", TypeIndex = TypeLeaf, Position = position + Vector3.UnitY * (3.5f * s),
                Direction = -Vector3.UnitY, Shape = EmitterShape.Box,
                ShapeSize = new Vector3(4.5f * s, 0.6f * s, 4.5f * s),
                Rate = 26f * s, SpeedMin = 0.2f, SpeedMax = 1.0f, SpreadAngle = 1.2f, SizeScale = s,
                RandomHue = 0.15f,
            },
            ParticleEffectKind.Fireworks => new ParticleEmitter
            {
                Name = "Fireworks", TypeIndex = TypeFireworkRocket, Position = position, Direction = Vector3.UnitY,
                Shape = EmitterShape.Disc, ShapeSize = new Vector3(1.5f * s, 0f, 1.5f * s),
                Rate = 1.8f * s, SpeedMin = 8.5f * s, SpeedMax = 12.5f * s, SpreadAngle = 0.22f, SizeScale = s,
            },
            ParticleEffectKind.LaserBeam => new ParticleEmitter
            {
                Name = "Laser Beam", TypeIndex = TypeLaserBolt, Position = position, Direction = dir,
                Rate = 500f * s, SpeedMin = 35f, SpeedMax = 36f, SpreadAngle = 0.003f, SizeScale = s,
            },
            ParticleEffectKind.WallDebris => new ParticleEmitter
            {
                Name = "Debris Shower", TypeIndex = TypeDebrisRock, Position = position + Vector3.UnitY * (2f * s),
                Direction = dir, Shape = EmitterShape.Box, ShapeSize = new Vector3(1.5f * s, 0.4f * s, 1.5f * s),
                Rate = 45f * s, SpeedMin = 0.5f, SpeedMax = 3.5f, SpreadAngle = 1.0f, SizeScale = s,
            },
            _ => new ParticleEmitter
            {
                Name = "Explosion Spawner", TypeIndex = TypeExplosionFireball, Position = position,
                Direction = Vector3.UnitY, Rate = 20f * s, SpeedMin = 2f, SpeedMax = 6f, SpreadAngle = MathF.PI,
                SizeScale = s,
            },
        };
    }

    internal static ParticleEmitBatch Batch(i32 typeIndex, Vector3 position, Vector3 direction, u32 count,
        f32 speedMin, f32 speedMax, f32 spreadAngle, f32 sizeScale = 1f, EmitterShape shape = EmitterShape.Point,
        Vector3 shapeSize = default, Vector4? colorTint = null, f32 lifeScale = 1f, f32 randomHue = 0f,
        Vector3 originOffset = default)
    {
        var tint = colorTint ?? Vector4.One;
        return new ParticleEmitBatch
        {
            Position = new vec3(position.X, position.Y, position.Z),
            Direction = new vec3(direction.X, direction.Y, direction.Z),
            Count = count,
            ShapeSize = new vec3(shapeSize.X, shapeSize.Y, shapeSize.Z),
            Shape = (u32)shape,
            ColorTint = new vec4(tint.X, tint.Y, tint.Z, tint.W),
            OriginOffset = new vec3(originOffset.X, originOffset.Y, originOffset.Z),
            TypeIndex = (u32)typeIndex,
            SpeedMin = speedMin,
            SpeedMax = speedMax,
            SpreadAngle = spreadAngle,
            SizeScale = sizeScale,
            LifeScale = lifeScale,
            RandomHue = randomHue,
        };
    }
}
