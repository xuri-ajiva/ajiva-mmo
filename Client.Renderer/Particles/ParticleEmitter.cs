using System.Numerics;

namespace Client.Renderer.Particles;

/// <summary>Opaque handle returned by <see cref="ParticleSystem.Add"/>.</summary>
public readonly record struct ParticleEmitterHandle(u64 Id);

/// <summary>Pool usage read back asynchronously from the GPU when <see cref="ParticleSystem.ReadStats"/> is enabled.</summary>
public readonly record struct ParticleStats(u32 Alive, u32 Dead, u32 Capacity, u32 ActiveLights = 0);

/// <summary>Continuous or timed particle emitter managed by <see cref="ParticleSystem"/>.</summary>
public sealed class ParticleEmitter
{
    public string Name { get; set; } = "Emitter";
    public i32 TypeIndex { get; set; }
    public Vector3 Position { get; set; }
    public Vector3 Direction { get; set; } = Vector3.UnitY;
    public EmitterShape Shape { get; set; } = EmitterShape.Point;
    public Vector3 ShapeSize { get; set; } = Vector3.Zero;
    public Vector3 OriginOffset { get; set; } = Vector3.Zero;
    public f32 Rate { get; set; } = 40f;
    public f32 SpeedMin { get; set; } = 2f;
    public f32 SpeedMax { get; set; } = 5f;
    public f32 SpreadAngle { get; set; } = 0.5f;
    public f32 SizeScale { get; set; } = 1f;
    public f32 LifeScale { get; set; } = 1f;
    public Vector4 ColorTint { get; set; } = Vector4.One;
    public f32 RandomHue { get; set; }
    public bool Enabled { get; set; } = true;

    /// <summary>How long the emitter runs before removing itself; 0 or less runs indefinitely.</summary>
    public f32 Lifetime { get; set; }

    /// <summary>Optional unshadowed point light emitted at <see cref="Position"/> while active.</summary>
    public Vector3 LightColor { get; set; }

    /// <summary>Reach of the emitter's optional point light in metres; 0 disables it.</summary>
    public f32 LightRadius { get; set; }

    /// <summary>Relative flicker amplitude (0..0.5) for the emitter's optional point light.</summary>
    public f32 LightFlicker { get; set; }

    internal f32 Age { get; set; }
    internal f32 Accumulator { get; set; }
}
