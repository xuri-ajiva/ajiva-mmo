using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Server.GameServer.Border;
using Tests.Server.Scenes;
using Xunit;

namespace Tests.Server;

/// <summary>
/// Two workers that meet at x = 0 and a client that sees both. Whatever happens to a handover, there is one crate, owned
/// by one worker, and the client has it under the same local entity all the time.
/// </summary>
public sealed class BorderHandoverTests(ITestOutputHelper output)
{
    private const f32 Dt = 0.02f; // the cluster's tick
    private static readonly SpacialGridInfo Grid = new(new ChunkCoord(16, 16, 16, 1));

    /// <summary>A crate slides west over the border, on links that are ever slower or lose what they carry.</summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(6, false)] // too slow for the first check
    [InlineData(1, true)]
    public void A_crate_crosses_once_on_any_link(i32 delay, bool losesAnswers)
    {
        var pair = new Pair((u64)delay);
        var crate = pair.Slide(pair.East, new Vector3(3, 0.5f, 4), new Vector3(-6, 0, 0));
        // The new owner took it, but the old one doesn't hear that for a while and must not keep a second one.
        if (losesAnswers) pair.Borders.Lost = (from, _) => from == pair.West.Id && pair.Tick < 150;

        pair.Run(400);

        var (owner, _) = Assert.Single(pair.Owned());
        Assert.Same(pair.West, owner);
        Assert.False(pair.East.World.IsAlive(crate));
        Assert.Equal(1, pair.West.Handover!.Counts.Taken);
        Assert.Equal(0, pair.West.Handover.Counts.Insisted);
        Assert.Equal((0, 0), pair.West.Handover.Pending);
        Assert.Equal((0, 0), pair.East.Handover!.Pending);
        Assert.Equal(delay >= 3, pair.West.Handover.Counts.Late > 0);
        pair.AssertClientNeverLostIt();
    }

    [Fact]
    public void What_the_two_sides_see_differently_is_settled_by_the_side_it_is_on()
    {
        // Only the west knows of the wall that stands just behind the border.
        var pair = new Pair(1) { Borders = { WithoutMirrors = true } };
        pair.West.SpawnBox(new Vector3(-1.2f, 1, 4), new Vector3(0.5f, 1, 2), BodyType.Static);
        pair.Run(20);
        pair.Slide(pair.East, new Vector3(1.5f, 0.5f, 4), new Vector3(-5, 0, 0));
        pair.Run(300);

        var counts = pair.West.Handover!.Counts;
        output.WriteLine($"{counts}");
        Assert.Equal(BorderHandover.MaxDisagreements, counts.Disagreed);
        Assert.Equal((1, 1), (counts.Taken, counts.Insisted));
        Assert.Equal(2, pair.Owned().Count); // the wall and the crate
        pair.AssertClientNeverLostIt();
    }

    [Fact]
    public void Resting_bodies_change_hands_asleep_and_without_a_neighbour_nothing_does()
    {
        var pair = new Pair(1);
        var resting = pair.East.SpawnBox(new Vector3(-2, 0.5f, 4), new Vector3(0.5f), BodyType.Dynamic);
        pair.East.World.Velocity.Edit(resting).Resting = true;
        // North of both regions is nobody's: it stays with the one that had it, in view.
        var beyond = pair.East.SpawnBox(new Vector3(4, 0.5f, 63), new Vector3(0.5f), BodyType.Dynamic);
        pair.East.World.Velocity.Edit(beyond).Linear = new Vector3(0, 0, 4);
        pair.Run(200);

        Assert.True(pair.East.World.Position.Get(beyond).Value.Z > 64);
        Assert.Equal(1, pair.West.Handover!.Counts.Taken);
        var taken = Assert.Single(pair.Owned(), owned => owned.Worker == pair.West).Entity;
        Assert.Equal(new Vector3(-2, 0.5f, 4), pair.West.World.Position.Get(taken).Value); // never woke, so never moved
        Assert.True(pair.West.World.Velocity.Get(taken).Resting);
        pair.AssertClientNeverLostIt();
    }

    [Fact]
    public void A_loose_part_brings_its_pieces()
    {
        var pair = new Pair(1);
        ConvexHull[] pieces = [ConvexHull.Box(new Vector3(0.5f, 0.3f, 0.5f)), ConvexHull.Box(new Vector3(0.3f, 0.4f, 0.8f))];
        var part = pair.Slide(pair.East, new Vector3(2, 0.45f, 4), new Vector3(-5, 0, 0));
        pair.East.World.RigidBody.Edit(part).Shape = ColliderShape.Pieces;
        pair.East.World.Store<LoosePart>().Set(part, new LoosePart { Structure = new NetEntId(pair.East.Id, new EntityId(99, 1)) });
        pair.East.Destructibles.Adopt(part, pieces);
        pair.Run(150);

        var (owner, taken) = Assert.Single(pair.Owned());
        Assert.Same(pair.West, owner);
        Assert.Equal(0, owner.Handover!.Counts.Insisted); // so its body there moved like the one here
        var there = owner.Destructibles.PiecesOf(taken)!;
        Assert.Equal(pieces.Select(p => p.VertexList.ToArray()), there.Select(p => p.VertexList.ToArray()));
        Assert.InRange(owner.World.Position.Get(taken).Value.Y, 0.3f, 0.5f);
    }

    private sealed class Pair
    {
        public readonly SceneWorker East, West;
        public readonly SceneBorders Borders;
        private readonly SceneClient _client;
        private HashSet<EntityId>? _seen;
        private readonly List<string> _lost = [];

        public Pair(u64 delay)
        {
            var level = new LevelColliderSet([new StaticCollider(ConvexHull.Box(new Vector3(100, 1, 100)),
                new RigidTransform(new Vector3(0, -1, 0), Quaternion.Identity), new PhysicsMaterial(0.05f, 0, 1000), "ice")], 0, 0);
            East = new SceneWorker(0, new HyperAreaCoord(new ChunkCoord(0, -4, -4, 0), new ChunkExtent(4, 8, 8, 1)), Grid, level);
            West = new SceneWorker(1, new HyperAreaCoord(new ChunkCoord(-4, -4, -4, 0), new ChunkExtent(4, 8, 8, 1)), Grid, level);
            _client = new SceneClient(Grid, level);
            Borders = new SceneBorders([East, West], Grid, _client, delay);
        }

        public u64 Tick { get; private set; }

        public EntityId Slide(SceneWorker worker, Vector3 at, Vector3 velocity)
        {
            var crate = worker.SpawnBox(at, new Vector3(0.5f), BodyType.Dynamic);
            worker.World.Velocity.Edit(crate).Linear = velocity;
            _seen = null;
            return crate;
        }

        public void Run(i32 ticks)
        {
            for (var i = 0; i < ticks; i++)
            {
                Tick++;
                Borders.Tick(East, Tick, Dt);
                Borders.Tick(West, Tick, Dt);
                var now = _client.AllVisible(out _);
                if (i > 10) _seen ??= now; // chunks come at different paces at first
                // For the ticks until the old owner hears of it, one entity is in a chunk of each.
                if (_seen is not null && !now.SetEquals(_seen)) _lost.Add($"tick {Tick}: {now.Count} entities");
                East.Physics.Step(Dt);
                West.Physics.Step(Dt);
                _client.Physics.StepAll(Dt);
                _client.Corrections.Clear();
            }
        }

        /// <summary>What players get: entities in a worker's grid.</summary>
        public List<(SceneWorker Worker, EntityId Entity)> Owned()
        {
            var owned = new List<(SceneWorker, EntityId)>();
            foreach (var worker in new[] { East, West })
            foreach (var entity in worker.World.Query(worker.World.Spacial)) owned.Add((worker, entity));
            return owned;
        }

        public void AssertClientNeverLostIt()
        {
            Assert.Empty(_lost);
            _client.AllVisible(out var twice);
            Assert.Equal(0, twice);
            Assert.Equal(0, _client.Unreadable);
            foreach (var (worker, entity) in Owned())
            {
                var shown = _client.World.Store<Position>().Get(_client.Ids[(worker.Index, entity)]).Value;
                Assert.True(Vector3.Distance(shown, worker.World.Position.Get(entity).Value) < 0.02f);
            }
        }
    }
}
