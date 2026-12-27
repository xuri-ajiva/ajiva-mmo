using Engine.Client.Renderer.ClientCommon;
using System.Numerics;
using Engine.Client.Renderer.Particles;
using Engine.Common.Core.Ecs;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class EntityEmittersTests
{
    private readonly NClientEcsWorld _world = new();
    private readonly ParticleSystem _particles = new();
    private readonly EntityEmitters _emitters;
    private readonly EntityId _entity;

    public EntityEmittersTests()
    {
        _emitters = new EntityEmitters(_world, _particles);
        _entity = _world.CreateEntity();
        _world.Position.Set(_entity, new Position(new Vector3(1, 2, 3)));
    }

    /// <summary>Lets a frame pass and returns what was emitted in it.</summary>
    private Engine.Client.Renderer.Wgsl.ParticleEmitBatch[] Frame(float seconds = 0.1f)
    {
        _emitters.Update(seconds);
        _particles.CollectFrameWork(seconds, out var batches, out _);
        var emitted = batches.ToArray();
        _particles.ClearFrameQueues();
        return emitted;
    }

    [Fact]
    public void Once_bursts_after_its_delay_and_again_when_activated_again()
    {
        var once = new Emitter { Effect = ParticleEffectKind.Fountain, Mode = EmitterMode.Once, Delay = 0.25f, Offset = Vector3.UnitY };
        _world.Emitter.Set(_entity, once);
        Assert.Empty(Frame());
        Assert.Empty(Frame());
        Assert.Equal(3f, Assert.Single(Frame()).Position.y);
        for (var i = 0; i < 5; i++) Assert.Empty(Frame());

        _world.Emitter.Set(_entity, once with { Mode = EmitterMode.Off });
        for (var i = 0; i < 5; i++) Assert.Empty(Frame());
        _world.Emitter.Set(_entity, once with { Delay = 0 });
        Assert.Single(Frame());
        Assert.Equal(0, _particles.EmitterCount);
    }

    [Fact]
    public void Continuous_follows_its_entity_until_that_is_gone()
    {
        _world.Emitter.Set(_entity, new Emitter { Effect = ParticleEffectKind.Sparks });
        Assert.NotEmpty(Frame());
        _world.Position.Set(_entity, new Position(new Vector3(7, 0, 0)));
        _world.Rotation.Set(_entity, new Rotation(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 2)));
        var moved = Assert.Single(Frame());
        Assert.Equal(7f, moved.Position.x);
        Assert.Equal(1f, moved.Direction.x, 3);

        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2);
        _world.Emitter.Set(_entity, new Emitter { Effect = ParticleEffectKind.Sparks, Rotation = turn });
        Assert.Equal(1f, Assert.Single(Frame()).Direction.z, 3);

        _particles.Clear();
        Assert.NotEmpty(Frame());
        Assert.Equal(1, _particles.EmitterCount);

        _world.DeleteEntity(_entity);
        Assert.Empty(Frame());
        Assert.Equal(0, _particles.EmitterCount);
    }
}
