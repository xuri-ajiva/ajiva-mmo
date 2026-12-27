using System.Diagnostics;
using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Server.GameServer.Border;
using Tests.Server.Scenes;
using Xunit;

namespace Tests.Server;

/// <summary>Two workers that meet at x = 0, with calls between them a tick late: their bodies collide across it.</summary>
public sealed class BorderMirrorTests(ITestOutputHelper output)
{
    private const f32 Dt = 0.02f; // the cluster's tick
    private static readonly SpacialGridInfo Grid = new(new ChunkCoord(16, 16, 16, 1));

    [Fact]
    public void Crates_that_meet_at_the_border_bounce_off_each_other()
    {
        var (east, west, borders) = Pair();
        var left = Slide(west, new Vector3(-2, 0.5f, 4), 3);
        var right = Slide(east, new Vector3(2, 0.5f, 4), -3);
        // One that rests across the border from one that comes.
        var resting = west.SpawnBox(new Vector3(-0.6f, 0.5f, 10), new Vector3(0.5f), BodyType.Dynamic);
        var coming = Slide(east, new Vector3(3, 0.5f, 10), -3);
        var closest = f32.MaxValue;
        for (var tick = 1ul; tick <= 200; tick++)
        {
            Step(borders, tick, east, west);
            closest = Math.Min(closest, X(east, right) - X(west, left));
            Assert.True(X(east, coming) - X(west, resting) > 0.9f, $"tick {tick}: the crate went into the resting one");
        }

        output.WriteLine($"Closest {closest:F3} m, then {X(west, left):F2} and {X(east, right):F2}; the resting one was pushed to " +
                         $"{X(west, resting):F2}, the other stopped at {X(east, coming):F2}");
        Assert.InRange(closest, 0.9f, 1.3f); // touched, but at most 10 cm into each other
        Assert.True(X(west, resting) < -0.7f); // got the push
        Assert.Equal((2, 2), (Owned(east), Owned(west)));
        Assert.Equal((0, 0), (east.Handover!.Counts.Taken, west.Handover!.Counts.Taken));
    }

    /// <summary>A heap falls onto the border. It must come to rest, on both sides, as one worker's heap does.</summary>
    [Fact]
    public void A_heap_on_the_border_comes_to_rest()
    {
        var alone = Heap(split: false);
        var split = Heap(split: true);
        output.WriteLine($"One worker: at rest after {alone.RestAt * Dt:F1} s, {alone.Deepest * 100:F1} cm into each other, {alone.Height:F2} m high on average");
        output.WriteLine($"Two: at rest after {split.RestAt * Dt:F1} s, {split.Deepest * 100:F1} cm, {split.Height:F2} m high; {split.Notes}");

        Assert.True(split.RestAt < 500, "the heap didn't come to rest");
        Assert.True(split.Deepest < alone.Deepest + 0.05f);
        Assert.True(split.Height > 0.8f * alone.Height, "the border pushed the heap apart");
        Assert.Equal(split, Heap(split: true)); // to the last bit: what goes wrong in lockstep can be looked at again
    }

    [Fact]
    public void Mirrors_follow_what_happens_to_their_entity_and_go_with_the_connection()
    {
        var (east, west, borders) = Pair();
        var near = east.SpawnBox(new Vector3(1, 0.5f, 4), new Vector3(0.5f), BodyType.Dynamic);
        east.SpawnBox(new Vector3(4, 0.5f, 4), new Vector3(0.5f), BodyType.Dynamic); // nothing of the west's touches it
        var house = east.World.CreateEntity();
        east.World.Position.Set(house, new Position(new Vector3(2, 0, 10)));
        east.World.Rotation.Set(house, new Rotation(Quaternion.Identity));
        east.World.Store<Destructible>().Set(house, new Destructible { Width = 3, Depth = 3, Rows = 2, Material = SurfaceMaterial.Stone });
        east.World.Place(house);
        east.Destructibles.Sync();
        var tick = 0ul;
        Run(80);

        Assert.Equal(2, west.Handover!.MirrorCount);
        Assert.Equal(0, Owned(west)); // in no chunk, so never sent to anyone
        var quiet = borders.MirrorBytes;
        Run(50);
        Assert.Equal(quiet, borders.MirrorBytes); // nothing moves, nothing is sent

        var before = Pieces(west);
        Assert.Equal(east.Destructibles.States[house].StandingPieces.Length, before);
        east.Destructibles.Cut(house, new CutTool(CutToolKind.Beam, new Vector3(0, 0.6f, 0), new Vector3(6, 0, 0), 0.4f));
        east.World.Store<Destructible>().Edit(house).Cuts = east.Destructibles.States[house].Cuts;
        east.World.Scale.Edit(near).Value = new Vector3(2);
        Run(5);
        Assert.NotEqual(before, Pieces(west));
        Assert.Equal(east.Destructibles.States[house].StandingPieces.Length, Pieces(west));
        Assert.Contains(west.World.Mirrors, mirror => west.World.Scale.TryGet(mirror, out var scale) && scale.Value == new Vector3(2));

        borders.Connection++; // each worker starts over on a new connection
        borders.Reopen();
        Run(5);
        Assert.Equal((2, 2), (west.Handover.MirrorCount, west.World.Mirrors.Count));

        east.World.DeleteEntity(near);
        Run(3);
        Assert.Equal(1, west.Handover.MirrorCount);
        borders.Close(east.Id, west.Id);
        west.Handover.Tick(++tick, Dt);
        Assert.Equal((0, 0), (west.Handover.MirrorCount, west.World.Mirrors.Count));

        i32 Pieces(SceneWorker worker) => Assert.Single(worker.Destructibles.States).Value.StandingPieces.Length;

        void Run(i32 ticks)
        {
            for (var i = 0; i < ticks; i++)
            {
                Step(borders, ++tick, east, west);
                west.Destructibles.Sync();
            }
        }
    }

    /// <summary>
    /// A beam of the west's reaches 10 m into the east and sweeps a crate along. The west has the crate while the beam
    /// is near it, or the beam wouldn't feel it, and no other; and drops it once the beam is gone.
    /// </summary>
    [Fact]
    public void What_a_big_body_reaches_over_the_border_is_mirrored_while_it_does()
    {
        var (east, west, borders) = Pair();
        var beam = west.SpawnBox(new Vector3(-2, 0.5f, 3), new Vector3(12, 0.5f, 0.5f), BodyType.Dynamic);
        var crate = east.SpawnBox(new Vector3(8, 0.5f, 9), new Vector3(0.5f), BodyType.Dynamic);
        east.SpawnBox(new Vector3(8, 0.5f, -4), new Vector3(0.5f), BodyType.Dynamic); // out of the beam's way
        var tick = 0ul;
        Run(20);
        Assert.Equal(0, west.Handover!.MirrorCount); // the beam isn't near anything yet
        Assert.Equal(1, east.Handover!.MirrorCount);

        west.World.Velocity.Edit(beam).Linear = new Vector3(0, 0, 6);
        var most = 0;
        Run(110, () =>
        {
            most = Math.Max(most, west.Handover.MirrorCount);
            Assert.True(Overlap(BoxOf(west, beam), new Vector3(24, 1, 1), BoxOf(east, crate), Vector3.One) < 0.1f, $"tick {tick}: the crate is in the beam");
        });
        var (pushed, turned) = (east.World.Position.Get(crate).Value, west.World.Velocity.Get(beam).Angular.Y);
        output.WriteLine($"Crate pushed to {pushed:F2}, the beam turns {turned:F3} rad/s from it");
        Assert.Equal(1, most);
        Assert.True(pushed.Z > 9.5f, "the beam didn't push the crate");
        Assert.True(MathF.Abs(turned) > 0.001f, "the beam didn't feel the crate");

        west.World.Velocity.Edit(beam).Linear = new Vector3(-10, 0, 0);
        Run(100 + 60);
        Assert.Equal((0, 0), (west.Handover.MirrorCount, east.Handover.MirrorCount));

        void Run(i32 ticks, Action? check = null)
        {
            for (var i = 0; i < ticks; i++)
            {
                Step(borders, ++tick, east, west);
                check?.Invoke();
            }
        }

        static (Vector3, Quaternion) BoxOf(SceneWorker worker, EntityId id) =>
            (worker.World.Position.Get(id).Value, worker.World.Rotation.Get(id).Value);
    }

    /// <summary>
    /// Two layers of crates, one falling onto the other where four workers meet. A worker that is too slow falls behind
    /// in its ticks, by <paramref name="behind"/> here, and the workers' numbers for the same moment differ from then on.
    /// </summary>
    [Theory(Explicit = true)]
    [InlineData(1, 0)]
    [InlineData(4, 0)]
    [InlineData(4, 7)]
    [InlineData(4, 60)]
    [InlineData(4, 300)]
    public void Two_layers_dropped_where_four_workers_meet(i32 count, i32 behind)
    {
        const i32 half = 12;
        var clock = Stopwatch.StartNew();
        i64 mirrors = 0;
        var grid = new SpacialGridInfo(new ChunkCoord(32, 32, 32, 1));
        var level = Ground(0.7f);
        SceneWorker[] workers = count == 1
            ? [new SceneWorker(0, new HyperAreaCoord(new ChunkCoord(-100, -100, -100, 0), new ChunkExtent(200, 200, 200, 1)), grid, level)]
            : [.. new[] { (0, 0), (-100, 0), (-100, -100), (0, -100) }.Select((corner, i) => new SceneWorker(i,
                new HyperAreaCoord(new ChunkCoord(corner.Item1, -100, corner.Item2, 0), new ChunkExtent(100, 200, 100, 1)), grid, level))];
        var borders = new SceneBorders(workers, grid, null, delay: 1);
        var ticks = workers.Select(worker => 1000 - (u64)(worker.Index * behind / 3)).ToArray();
        var spawned = Drop(100, 2) + Drop(32, 1.2f);
        for (var step = 1; step <= 900; step++)
        {
            foreach (var worker in workers) borders.Tick(worker, ++ticks[worker.Index], Dt, (u64)step);
            foreach (var worker in workers) worker.Physics.Step(Dt);
            mirrors += workers.Sum(worker => worker.Handover!.MirrorCount);
            if (step is 300 or 600 or 900)
            {
                output.WriteLine($"{count} workers, {behind} ticks apart, {step * Dt:F0} s: {Report()}");
                mirrors = 0;
            }
        }

        var boxes = Boxes(workers);
        Assert.Equal(spawned, boxes.Count);
        Assert.True(boxes.TrueForAll(box => box.At.Y > 0.4f), "a crate sank into the ground");
        Assert.DoesNotContain(boxes, box => box.Awake);
        Assert.True(Deepest(boxes, out _) < 0.05f);

        i32 Drop(f32 height, f32 spacing)
        {
            var dropped = 0;
            for (f32 x = -half; x < half; x += spacing)
            for (f32 z = -half; z < half; z += spacing, dropped++)
                workers.First(w => w.Owns(new ChunkCoord((i32)MathF.Floor(x / 32), 0, (i32)MathF.Floor(z / 32), 0)))
                    .SpawnRotatingBox(new Vector3(x, height, z));
            return dropped;
        }

        string Report()
        {
            var now = Boxes(workers);
            var deepest = Deepest(now, out var pairs);
            return $"{clock.Elapsed.TotalSeconds:F1} s of work, {mirrors / 300} mirrors on average, {borders.MirrorBytes >> 10} KiB; {now.Count} of {spawned} crates, {now.Count(box => box.Awake)} awake, {pairs} pairs deeper than 3 cm, worst {deepest * 100:F0} cm, " +
                   $"lowest {now.Min(box => box.At.Y):F2} m; {string.Join(", ", workers.Select(w => w.Handover!.Counts).Select(c => $"{c.Taken}/{c.Insisted}/{c.Disagreed}/{c.Late}"))} taken/insisted/disagreed/late";
        }
    }

    private static List<(Vector3 At, Quaternion Turned, bool Awake)> Boxes(SceneWorker[] workers)
    {
        var boxes = new List<(Vector3, Quaternion, bool)>();
        foreach (var worker in workers)
        foreach (var id in worker.World.Query(worker.World.Spacial))
            boxes.Add((worker.World.Position.Get(id).Value, worker.World.Rotation.Get(id).Value, !worker.World.Velocity.Get(id).Resting));
        return boxes;
    }

    /// <param name="pairs">How many are more than 3 cm into each other.</param>
    private static f32 Deepest(List<(Vector3 At, Quaternion Turned, bool Awake)> boxes, out i32 pairs)
    {
        (var deepest, pairs) = (0f, 0);
        for (var i = 0; i < boxes.Count; i++)
        for (var j = i + 1; j < boxes.Count; j++)
        {
            if (Vector3.DistanceSquared(boxes[i].At, boxes[j].At) > 3) continue;
            var deep = Overlap((boxes[i].At, boxes[i].Turned), (boxes[j].At, boxes[j].Turned));
            deepest = Math.Max(deepest, deep);
            if (deep > 0.03f) pairs++;
        }

        return deepest;
    }

    private static (i32 RestAt, f32 Deepest, f32 Height, string Notes) Heap(bool split)
    {
        var level = Ground(0.6f);
        SceneWorker[] workers = split
            ? [Worker(0, 0, 4, level), Worker(1, -4, 4, level)]
            : [Worker(0, -4, 8, level)];
        var borders = new SceneBorders(workers, Grid, null, delay: 1);
        var random = new Random(5);
        for (var layer = 0; layer < 5; layer++)
        for (var x = -2; x < 2; x++)
        for (var z = 0; z < 4; z++)
        {
            var at = new Vector3(x + 0.5f + (f32)random.NextDouble() * 0.6f - 0.3f, 1.5f + layer * 1.6f, 8 + z + (f32)random.NextDouble() * 0.4f);
            var worker = workers.First(w => w.Owns(new ChunkCoord((i32)MathF.Floor(at.X / 16), 0, 0, 0)));
            var box = worker.SpawnBox(at, new Vector3(0.5f), BodyType.Dynamic);
            worker.World.Rotation.Edit(box).Value = Quaternion.CreateFromYawPitchRoll((f32)random.NextDouble() * 3, 0.3f, 0.2f);
        }

        var restAt = 1000;
        for (var tick = 1; tick <= 1000; tick++)
        {
            Step(borders, (u64)tick, workers);
            var awake = 0;
            foreach (var worker in workers)
                for (var i = 0; i < worker.Physics.Physics.AwakeCount; i++)
                    if (worker.Physics.Physics.Get(worker.Physics.Physics.AwakeBody(i)).Type == BodyType.Dynamic) awake++;
            if (awake > 0) restAt = 1000;
            else if (restAt == 1000) restAt = tick;
        }

        var boxes = new List<(Vector3 At, Quaternion Turned)>();
        foreach (var worker in workers)
        foreach (var entity in worker.World.Query(worker.World.Spacial))
            boxes.Add((worker.World.Position.Get(entity).Value, worker.World.Rotation.Get(entity).Value));
        Assert.Equal(80, boxes.Count);
        var deepest = 0f;
        for (var i = 0; i < boxes.Count; i++)
        for (var j = i + 1; j < boxes.Count; j++)
            deepest = Math.Max(deepest, Overlap(boxes[i], boxes[j]));
        return (restAt, deepest, boxes.Average(box => box.At.Y), string.Join("; ", workers.Select(worker => worker.Handover!.Counts)) +
                                                              $"; {borders.MirrorBytes / 1024} KiB of mirrors");
    }

    private static f32 Overlap((Vector3 At, Quaternion Turned) a, (Vector3 At, Quaternion Turned) b) =>
        Overlap(a, Vector3.One, b, Vector3.One);

    /// <summary>How deep two boxes are in each other: the least overlap over the axes that can separate them.</summary>
    private static f32 Overlap((Vector3 At, Quaternion Turned) a, Vector3 sizeA, (Vector3 At, Quaternion Turned) b, Vector3 sizeB)
    {
        Vector3[] units = [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];
        var (ofA, ofB) = (units.Select(u => Vector3.Transform(u, a.Turned)).ToArray(), units.Select(u => Vector3.Transform(u, b.Turned)).ToArray());
        var least = f32.MaxValue;
        foreach (var axis in ofA.Concat(ofB).Concat(ofA.SelectMany(p => ofB.Select(q => Vector3.Cross(p, q)))))
        {
            if (axis.LengthSquared() < 1e-4f) continue;
            var along = Vector3.Normalize(axis);
            var reach = 0f;
            for (var i = 0; i < 3; i++)
                reach += (MathF.Abs(Vector3.Dot(ofA[i], along)) * sizeA[i] + MathF.Abs(Vector3.Dot(ofB[i], along)) * sizeB[i]) * 0.5f;
            least = Math.Min(least, reach - MathF.Abs(Vector3.Dot(b.At - a.At, along)));
        }

        return Math.Max(least, 0);
    }

    private static void Step(SceneBorders borders, u64 tick, params SceneWorker[] workers)
    {
        foreach (var worker in workers) borders.Tick(worker, tick, Dt);
        foreach (var worker in workers) worker.Physics.Step(Dt);
    }

    private static (SceneWorker East, SceneWorker West, SceneBorders Borders) Pair()
    {
        var level = Ground(0.05f);
        var (east, west) = (Worker(0, 0, 4, level), Worker(1, -4, 4, level));
        return (east, west, new SceneBorders([east, west], Grid, null, delay: 1));
    }

    private static SceneWorker Worker(i32 index, i32 x, u32 width, LevelColliderSet level) =>
        new(index, new HyperAreaCoord(new ChunkCoord(x, -4, -4, 0), new ChunkExtent(width, 8, 8, 1)), Grid, level);

    private static LevelColliderSet Ground(f32 friction) => new([new StaticCollider(ConvexHull.Box(new Vector3(100, 1, 100)),
        new RigidTransform(new Vector3(0, -1, 0), Quaternion.Identity), new PhysicsMaterial(friction, 0, 1000), "ground")], 0, 0);

    private static EntityId Slide(SceneWorker worker, Vector3 at, f32 speed)
    {
        var crate = worker.SpawnBox(at, new Vector3(0.5f), BodyType.Dynamic);
        worker.World.Velocity.Edit(crate).Linear = new Vector3(speed, 0, 0);
        return crate;
    }

    private static f32 X(SceneWorker worker, EntityId entity) => worker.World.Position.Get(entity).Value.X;

    private static i32 Owned(SceneWorker worker)
    {
        var count = 0;
        foreach (var _ in worker.World.Query(worker.World.Spacial)) count++;
        return count;
    }
}
