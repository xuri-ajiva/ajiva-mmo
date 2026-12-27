using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.SpacialPartitioning;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tests.Common.Physics;

/// <summary>
/// P9 without the wire: a server's and a client's copy of a house, cut the same way, stay the same; the loose parts get
/// their shapes and fall alike; a client that joins late gets the pieces whole and cuts on from there like the server.
/// </summary>
public sealed class DestructiblesTests
{
    private static readonly ServerId Server = new(3);

    [Fact]
    public void Copies_cut_alike_loose_parts_fall_alike_and_late_joiners_catch_up()
    {
        var server = new Side(EcsSide.Server);
        var client = new Side(EcsSide.Client);
        var house = new Destructible
        {
            Shape = DestructibleShape.BlockHouse, Width = 6, Depth = 5, Rows = 3, Material = SurfaceMaterial.Ice, // slides off
        };
        var at = new Vector3(10, 0, 5);
        var turned = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.4f);
        var onServer = server.AddHouse(house, at, turned);
        client.AddHouse(house, at, turned, onServer);

        // A beam through two walls, then a tilted slice through the top: both sides get the same result.
        CutTool[] cuts =
        [
            new(CutToolKind.Beam, at + new Vector3(-30, 1.5f, 0), new Vector3(30, 0, 0), 0.7f),
            new(CutToolKind.Plane, at + new Vector3(0, 2.2f, 0), Vector3.Normalize(new Vector3(0.4f, 1, 0.1f)), 0),
        ];
        var loose = 0;
        foreach (var tool in cuts)
        {
            var local = server.Destructibles.ToLocal(onServer, tool);
            var expected = server.Destructibles.Cut(onServer, local);
            var got = client.Destructibles.Cut(client.Entity(onServer), local);
            Assert.True(expected.Changed);
            Assert.Equal(expected.Removed, got.Removed);
            Assert.Equal((expected.Added, expected.FirstGroup, expected.Loose), (got.Added, got.FirstGroup, got.Loose));
            for (var group = expected.FirstGroup; group < expected.FirstGroup + expected.Loose; group++)
            {
                server.AddLoose(onServer, (u16)group);
                client.AddLoose(onServer, (u16)group);
                loose++;
            }
        }

        Assert.True(loose > 0, "the slice freed nothing");
        Assert.Equal(server.Volume(onServer), client.Volume(client.Entity(onServer)), 1e-4f);

        // Each loose part's body sits at its pieces' mass centre, not at the house's base.
        foreach (var part in server.LooseParts)
        {
            Structure.Centered(server.Destructibles.PiecesOf(part)!, out var center);
            Assert.True(center.Length() < 1e-3f, $"a loose part's mass is {center} from its origin");
        }

        // The loose parts get their shapes from the structure and fall the same on both sides.
        var starts = server.LooseParts.Select(e => server.Position(e)).ToArray();
        for (var i = 0; i < 100; i++)
        {
            server.Step();
            client.Step();
        }

        for (var i = 0; i < loose; i++)
        {
            Assert.True(server.World.Store<PhysicsBody>().Has(server.LooseParts[i]), "a loose part got no body");
            Assert.True(Vector3.Distance(server.Position(server.LooseParts[i]), starts[i]) > 0.2f, "a loose part didn't move");
            Assert.Equal(server.Position(server.LooseParts[i]), client.Position(client.LooseParts[i]));
        }

        // A late joiner gets the pieces whole, then cuts on like the server: the indices stayed the same.
        var late = new Side(EcsSide.Client);
        var lateHouse = late.AddHouse(house with { Cuts = 2 }, at, turned, onServer);
        late.Destructibles.Restore(lateHouse, 2, server.Destructibles.Encode(onServer));
        Assert.Equal(server.Volume(onServer), late.Volume(lateHouse), 1e-3f);
        Assert.Equal(server.Destructibles.States[onServer].LooseGroups.Count, late.Destructibles.States[lateHouse].LooseGroups.Count);

        var third = new CutTool(CutToolKind.Beam, at + new Vector3(0, 0.8f, -30), new Vector3(0, 0, 30), 0.5f);
        var thirdLocal = server.Destructibles.ToLocal(onServer, third);
        var serverThird = server.Destructibles.Cut(onServer, thirdLocal);
        var lateThird = late.Destructibles.Cut(lateHouse, thirdLocal);
        Assert.True(serverThird.Changed);
        Assert.Equal(serverThird.Removed, lateThird.Removed);
        Assert.Equal(serverThird.Added, lateThird.Added);
        Assert.Equal(server.Volume(onServer), late.Volume(lateHouse), 1e-3f);

        // Deleting the house takes its standing body out of the world.
        var standing = server.Destructibles.States[onServer].Standing;
        server.World.DeleteEntity(onServer);
        server.Destructibles.Sync();
        Assert.False(server.Physics.Physics.IsValid(standing));
    }

    /// <summary>A world with physics and destructibles, as a worker or a game client has them.</summary>
    private sealed class Side
    {
        public readonly EcsWorld World;
        public readonly EcsPhysics Physics;
        public readonly Destructibles Destructibles;
        public readonly List<EntityId> LooseParts = [];
        private readonly Dictionary<NetEntId, EntityId> _names = [];

        public Side(EcsSide side)
        {
            World = new EcsWorld(side);
            // As a game client has it: a part that comes loose at rest must still fall there.
            Physics = new EcsPhysics(World, World.DeletedBodies, NullLogger.Instance) { HoldBodiesAtRest = side == EcsSide.Client };
            Physics.SetStaticWorld([
                new StaticCollider(ConvexHull.Box(new Vector3(100, 1, 100)), new RigidTransform(new Vector3(0, -1, 0),
                    Quaternion.Identity), SurfaceMaterials.Get(SurfaceMaterial.Stone), "ground"),
            ]);
            Destructibles = new Destructibles(World, Physics.Physics,
                name => _names.TryGetValue(name, out var entity) ? entity : EntityId.Invalid);
            Physics.Shapes = Destructibles;
        }

        /// <param name="serverEntity">The server's entity, which names this one; this one's own when omitted.</param>
        public EntityId AddHouse(Destructible house, Vector3 at, Quaternion rotation, EntityId? serverEntity = null)
        {
            var entity = World.CreateEntity();
            World.Store<Position>().Set(entity, new Position(at));
            World.Store<Rotation>().Set(entity, new Rotation(rotation));
            World.Store<Destructible>().Set(entity, house);
            _names[new NetEntId(Server, serverEntity ?? entity)] = entity;
            Destructibles.Sync();
            return entity;
        }

        public EntityId Entity(EntityId serverEntity) => _names[new NetEntId(Server, serverEntity)];

        /// <summary>As the server spawns one and the client receives it: at its mass centre, with its group.</summary>
        public void AddLoose(EntityId serverStructure, u16 group)
        {
            var structure = Entity(serverStructure);
            var frame = Destructibles.FrameOf(structure);
            var entity = World.CreateEntity();
            World.Store<Position>().Set(entity, new Position(frame.Apply(Destructibles.States[structure].LooseCenters[group])));
            World.Store<Rotation>().Set(entity, new Rotation(frame.Rotation));
            World.Store<Velocity>().Set(entity, new Velocity());
            World.Store<RigidBody>().Set(entity, new RigidBody
            {
                Type = BodyType.Dynamic, Shape = ColliderShape.Pieces,
                Material = World.Store<Destructible>().Get(structure).Material,
            });
            World.Store<LoosePart>().Set(entity, new LoosePart { Structure = new NetEntId(Server, serverStructure), Group = group });
            LooseParts.Add(entity);
        }

        public void Step() => Physics.StepAll(1 / 30f);

        public Vector3 Position(EntityId entity) => World.Store<Position>().Get(entity).Value;

        public f32 Volume(EntityId structure) =>
            Destructibles.States[structure].StandingPieces.Sum(p => p.ComputeMass(1).Mass);
    }
}
