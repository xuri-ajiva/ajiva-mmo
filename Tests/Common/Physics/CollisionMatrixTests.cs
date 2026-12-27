using System.Numerics;
using System.Text;
using Engine.Common.Physics;
using Engine.Server.Core.Assets.Cooking;
using Xunit;
using static Tests.Common.Physics.PhysicsWorldTests;

namespace Tests.Common.Physics;

public sealed class CollisionMatrixTests
{
    private const CollisionLayer Ghost = (CollisionLayer)8;

    private static readonly Vector3 Down = -Vector3.UnitY;

    [Fact]
    public void Layers_that_ignore_each_other_pass_through_awake_asleep_and_on_foot()
    {
        var world = new PhysicsWorld { Matrix = new CollisionMatrix([new LayerPair(CollisionLayer.Player, CollisionLayer.Debris), new LayerPair(Ghost, CollisionLayer.Object)]) };
        world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(50, 1, 50)))
        {
            Type = BodyType.Static, Position = new Vector3(0, -1, 0), Layer = CollisionLayer.World,
        });
        var sleeping = Box(0, 0.5f, CollisionLayer.Object, asleep: true);
        var through = Box(0, 3, Ghost);
        var onTop = Box(6, 3, CollisionLayer.Debris);
        Box(6, 0.5f, CollisionLayer.Object, asleep: true);

        Box(12, 0.5f, CollisionLayer.Debris, asleep: true);
        var walker = new Character(new Vector3(10, 0, 0));
        Run(world, 2);
        for (var i = 0; i < 120; i++) walker.Step(world, new Vector3(3, 0, 0), jump: false, Dt);

        Assert.Equal(0.5f, world.Get(through).Origin.Y, 0.02f);
        Assert.False(world.Get(sleeping).IsAwake);
        Assert.Equal(1.5f, world.Get(onTop).Origin.Y, 0.02f);
        Assert.True(walker.Feet.X > 14, $"stopped at {walker.Feet}");

        // What was held up falls once the matrix lets it through.
        world.Matrix = new CollisionMatrix([new LayerPair(CollisionLayer.Debris, CollisionLayer.Object)]);
        Run(world, 2);
        Assert.Equal(0.5f, world.Get(onTop).Origin.Y, 0.02f);

        BodyId Box(f32 x, f32 y, CollisionLayer layer, bool asleep = false) => world.CreateBody(
            new BodyDesc(ConvexHull.Box(new Vector3(0.5f))) { Position = new Vector3(x, y, 0), Layer = layer, StartAsleep = asleep });
    }

    [Fact]
    public void Volumes_and_short_rays_only_notice_their_layers()
    {
        var world = new PhysicsWorld();
        world.SetVolumes([new PhysicsVolume(RigidTransform.Identity, new Vector3(100)) { Gravity = new Vector3(5, 0, 0), Discards = true, Layers = LayerMask.Of(Ghost) }]);
        var pulled = world.CreateBody(new BodyDesc(new SphereShape(0.5f)) { Layer = Ghost });
        var falls = world.CreateBody(new BodyDesc(new SphereShape(0.5f)) { Position = new Vector3(0, 3, 0) });
        world.Step(Dt);

        Assert.True(world.Get(pulled).LinearVelocity is { X: > 0, Y: 0 });
        Assert.True(world.Get(falls).LinearVelocity is { X: 0, Y: < 0 });
        Assert.Equal(pulled, Assert.Single(world.Discarded.ToArray()));

        var from = new Vector3(0, 10, 0);
        Assert.Equal(falls, world.RayCastNear(from, from + Down * 20, LayerMask.All)!.Value.Body);
        Assert.Equal(pulled, world.RayCastNear(from, from + Down * 20, LayerMask.Of(Ghost))!.Value.Body);
        Assert.Null(world.RayCastNear(from, from + Down * 5, LayerMask.All));
    }

    [Fact]
    public void A_project_names_the_layers_that_ignore_each_other()
    {
        var project = Load("""{ "name": "p", "collision": { "ignore": [["player", "Debris"], [8, "object"]] } }""");
        Assert.Equal([new LayerPair(CollisionLayer.Player, CollisionLayer.Debris), new LayerPair(Ghost, CollisionLayer.Object)], project.IgnoredLayers);
        Assert.Throws<InvalidDataException>(() => Load("""{ "name": "p", "collision": { "ignore": [["player", "ghosts"]] } }"""));

        static AssetProject Load(string json) => AssetProject.Load(new MemoryStream(Encoding.UTF8.GetBytes(json)), ".");
    }
}
