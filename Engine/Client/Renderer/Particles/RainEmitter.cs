using System.Numerics;

namespace Engine.Client.Renderer.Particles;

/// <summary>Keeps the air around the camera filled with the drops of <see cref="Rain"/>. Use from the render thread.</summary>
internal sealed class RainEmitter(ParticleSystem particles)
{
    /// <summary>Metres per second. Drops this small fall slowly.</summary>
    private const f32 FallSpeed = 2.4f;

    private const f32 DropsPerSecond = 55_000;

    /// <summary>In metres, from the camera to the sides of the box that drops start in.</summary>
    private static readonly Vector3 Reach = new(11, 5, 11);

    private readonly ParticleEmitter _drops = new()
    {
        Name = "Rain", TypeIndex = ParticleEffects.TypeDrizzle, Shape = EmitterShape.Box, ShapeSize = Reach, SpreadAngle = 0.06f,
    };

    private ParticleEmitterHandle? _handle;
    private u32 _clears;

    /// <summary>Call every frame, before the particles are simulated.</summary>
    public void Update(Rain rain, Vector3 wind, Vector3 camera)
    {
        if (_clears != particles.Clears) (_handle, _clears) = (null, particles.Clears);
        if (rain.Strength <= 0)
        {
            if (_handle is { } old) particles.Remove(old);
            _handle = null;
            return;
        }

        var velocity = wind - Vector3.UnitY * FallSpeed;
        var speed = velocity.Length();
        if (speed < 0.01f) return;
        _drops.Position = camera;
        _drops.Direction = velocity / speed;
        (_drops.SpeedMin, _drops.SpeedMax) = (speed * 0.8f, speed * 1.2f);
        _drops.Rate = DropsPerSecond * MathF.Min(rain.Strength, 1);
        _handle ??= particles.Add(_drops);
    }
}
