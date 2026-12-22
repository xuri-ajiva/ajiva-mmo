using System.Numerics;
using Common.Assets;
using Common.Ecs;
using Common.Physics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Common.Tests.Physics;

public class EcsPhysicsTests
{
    [Fact]
    public void Static_bodies_stay_when_others_come_and_go()
    {
        var world = new EcsWorld(EcsSide.Client);
        var physics = new EcsPhysics(world, world.DeletedBodies, NullLogger.Instance);
        var (floor, wall, roof) = (Box(0), Box(20), Box(40));
        physics.SetStaticWorld([floor, wall]);
        var first = Bodies();
        Assert.Equal(2, first.Count);

        physics.SetStaticWorld([roof, floor]);
        var second = Bodies();
        Assert.Equal(2, second.Count);
        Assert.Single(first.Intersect(second));

        physics.SetStaticWorld([]);
        Assert.Empty(Bodies());

        StaticCollider Box(float x) => new(ConvexHull.Box(new Vector3(1)), new RigidTransform(new Vector3(x, 0, 0), Quaternion.Identity),
            SurfaceMaterials.Get(SurfaceMaterial.Stone), "box");

        List<BodyId> Bodies()
        {
            List<BodyId> found = [];
            physics.Physics.Find(Aabb.Around(Vector3.Zero, new Vector3(100)), found);
            return found;
        }
    }

    /// <summary>
    /// A received state is led on by its velocities, which are the mass centre's: a body spinning in place about a centre
    /// far from its origin (a loose part in a structure's frame) stays in place, rather than swinging around its origin.
    /// </summary>
    [Fact]
    public void LeadMovesTheMassCentreAndTurnsAboutIt()
    {
        var world = new EcsWorld(EcsSide.Client);
        var physics = new EcsPhysics(world, world.DeletedBodies, NullLogger.Instance)
        {
            Lead = 0.1f,
            Shapes = new OneShape(new CompoundShape([
                new CompoundChild(ConvexHull.Box(new Vector3(0.5f))
                    .Transformed(new RigidTransform(new Vector3(3, 0, 0), Quaternion.Identity)), RigidTransform.Identity),
            ])),
        };

        var entity = world.CreateEntity();
        world.Store<Position>().Set(entity, new Position(new Vector3(0, 10, 0)));
        world.Store<Rotation>().Set(entity, new Rotation(Quaternion.Identity));
        world.Store<Velocity>().Set(entity, new Velocity { Linear = new Vector3(0, 0, 2), Angular = new Vector3(0, 5, 0) });
        world.Store<RigidBody>().Set(entity, new RigidBody { Type = BodyType.Dynamic, Shape = ColliderShape.Pieces });
        physics.SyncIn();
        physics.EndStep();

        // A state arrives: the centre is at (3, 10, 0), moving 2 m/s along z and turning 5 rad/s about y.
        world.Store<Position>().Edit(entity).Value = new Vector3(0, 10, 0.001f);
        physics.SyncIn();

        ref readonly var body = ref physics.Physics.Get(world.Store<PhysicsBody>().Get(entity).Body);
        var expected = new Vector3(3, 10, 0.001f + 2 * 0.1f);
        Assert.True(Vector3.Distance(body.Center, expected) < 1e-3f, $"the centre is at {body.Center}, not {expected}");
        var turned = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f);
        Assert.True(MathF.Abs(Quaternion.Dot(body.Rotation, turned)) > 0.9999f, $"turned to {body.Rotation}");
    }

    private sealed class OneShape(Shape shape) : IBodyShapes
    {
        public Shape? ShapeOf(EntityId entity) => shape;
    }
}
