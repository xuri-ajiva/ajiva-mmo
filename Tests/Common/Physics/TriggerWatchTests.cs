using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tests.Common.Physics;

public sealed class TriggerWatchTests
{
    private readonly EcsWorld _world = new(EcsSide.Server);
    private readonly List<string> _heard = [];
    private readonly Dictionary<EntityId, string> _names = [];

    [Fact]
    public void Tells_who_goes_in_and_out_of_the_triggers_it_watches()
    {
        List<BodyId> deleted = [];
        var physics = new EcsPhysics(_world, deleted, NullLogger.Instance, new PhysicsSettings { Gravity = Vector3.Zero });
        var copy = Body("copy", 5, CollisionLayer.Player);
        var watch = new TriggerWatch(physics, [new Listener(this)], entity => entity == copy);
        LevelTriggerVolume[] triggers =
        [
            new("plate", new Vector3(5, 0, 0), Quaternion.Identity, new Vector3(2), Layers: [CollisionLayer.Player]),
            new("unwatched", new Vector3(5, 0, 0), Quaternion.Identity, new Vector3(2)),
        ];
        var walker = Body("walker", 0, CollisionLayer.Player);
        Body("crate", 5, CollisionLayer.Object);
        var other = Body("other", 5.5f, CollisionLayer.Player);

        Step(triggers);
        Heard("+other");
        Move(walker, 4.5f);
        Step(triggers);
        Heard("+walker");
        Step(triggers);
        Heard();
        Move(walker, 0);
        _world.Store<PhysicsBody>().TryGet(other, out var body);
        deleted.Add(body.Body);
        _world.DeleteEntity(other);
        Step(triggers);
        Heard("-other", "-walker");

        Move(walker, 5);
        Step(triggers);
        Heard("+walker");
        Step([]);
        Heard("-walker");

        void Step(LevelTriggerVolume[] level)
        {
            physics.StepAll(0.02f);
            watch.Update(level);
        }
    }

    private void Heard(params string[] expected)
    {
        Assert.Equal(expected, _heard.Order());
        _heard.Clear();
    }

    private EntityId Body(string name, f32 x, CollisionLayer layer)
    {
        var entity = _world.CreateEntity();
        _names[entity] = name;
        _world.Store<Position>().Set(entity, new Position(new Vector3(x, 0, 0)));
        _world.Store<RigidBody>().Set(entity, new RigidBody
        {
            Type = BodyType.Kinematic, Shape = ColliderShape.Sphere, Size = new Vector3(0.1f), Layer = layer,
        });
        return entity;
    }

    private void Move(EntityId entity, f32 x) => _world.Store<Position>().Set(entity, new Position(new Vector3(x, 0, 0)));

    private sealed class Listener(TriggerWatchTests test) : ITriggerListener
    {
        public bool Watches(LevelTriggerVolume trigger) => trigger.Name == "plate";
        public void Entered(LevelTriggerVolume trigger, EntityId entity) => test._heard.Add($"+{test._names[entity]}");
        public void Left(LevelTriggerVolume trigger, EntityId entity) => test._heard.Add($"-{test._names[entity]}");
    }
}
