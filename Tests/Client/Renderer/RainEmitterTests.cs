using Engine.Client.Renderer;
using System.Numerics;
using Engine.Client.Renderer.Particles;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class RainEmitterTests
{
    [Fact]
    public void Rain_follows_the_camera_and_drifts_with_the_wind_until_it_stops()
    {
        var particles = new ParticleSystem();
        var rain = new RainEmitter(particles);

        rain.Update(new Rain(), Vector3.Zero, Vector3.Zero);
        Assert.Empty(particles.Emitters);

        rain.Update(new Rain(0.5f), new Vector3(3, 0, 0), new Vector3(1, 2, 3));
        rain.Update(new Rain(1f), new Vector3(3, 0, 0), new Vector3(4, 5, 6));
        var drops = Assert.Single(particles.Emitters).Emitter;
        Assert.Equal(new Vector3(4, 5, 6), drops.Position);
        Assert.True(drops.Direction is { X: > 0.5f, Y: < -0.5f, Z: 0 }, $"Falls towards {drops.Direction}");

        particles.Clear();
        rain.Update(new Rain(1f), Vector3.Zero, Vector3.Zero);
        Assert.Equal(-Vector3.UnitY, Assert.Single(particles.Emitters).Emitter.Direction);

        rain.Update(new Rain(), Vector3.Zero, Vector3.Zero);
        Assert.Empty(particles.Emitters);
    }
}
