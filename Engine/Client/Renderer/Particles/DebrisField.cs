using System.Numerics;

namespace Engine.Client.Renderer.Particles;

/// <summary>Material category for a P8c debris field.</summary>
public enum DebrisKind
{
    Rock,
    Brick,
    Glass,
}

/// <summary>Motion regime for a P8c debris field.</summary>
public enum DebrisMotion
{
    Still,
    Settling,
    Whirl,
}

/// <summary>
/// Client-side visual representation of a physics P8c debris field: a box volume populated with GPU-simulated rock,
/// brick, or glass chunks that collide with the depth buffer and can be stirred by passing bodies.
/// </summary>
public sealed class DebrisField
{
    private readonly ParticleSystem _system;
    private readonly ParticleEmitterHandle _handle;

    internal DebrisField(ParticleSystem system, ParticleEmitterHandle handle, Vector3 center, Vector3 halfExtents,
        DebrisKind kind, f32 density, DebrisMotion motion)
    {
        _system = system;
        _handle = handle;
        Center = center;
        HalfExtents = halfExtents;
        Kind = kind;
        Density = density;
        Motion = motion;
    }

    public Vector3 Center { get; }
    public Vector3 HalfExtents { get; }
    public DebrisKind Kind { get; }
    public f32 Density { get; }
    public DebrisMotion Motion { get; }

    /// <summary>Pushes resting or swirling chunks near <paramref name="position"/>.</summary>
    public void Stir(Vector3 position, Vector3 impulse, f32 radius = 4f, f32 radialPush = 2.5f) =>
        _system.Stir(position, impulse, radius, radialPush);

    /// <summary>Stops emitting new chunks for this field.</summary>
    public void Remove() => _system.Remove(_handle);
}
