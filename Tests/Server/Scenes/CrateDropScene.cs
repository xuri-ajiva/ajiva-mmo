using System.Diagnostics.Metrics;
using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using Engine.Common.Core.SpacialPartitioning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Engine.Server.Core;
using Engine.Server.Core.SpacialPartitioning;
using Engine.Server.GameServer;
using Engine.Server.GameServer.Systems;
using Engine.Server.GameServer.Visibility;
using Xunit;

namespace Tests.Server.Scenes;

/// <summary>
/// The editor's "spawn test grid" of rotating boxes, dropped onto a small level of triangle meshes (floor, pillars, a
/// ramp) over two workers that meet at x = 0, with one client that
/// takes both workers' chunk streams into one grid like the game client. Renders what the servers have next to what the
/// client has, and counts what differs. For looking, not for every test run.
/// </summary>
public sealed class CrateDropScene(ITestOutputHelper output)
{
    private const i32 ChunkSize = 16;
    private const f32 Dt = 0.02f; // the cluster ticks at 50 Hz
    private static readonly SpacialGridInfo Grid = new(new ChunkCoord(ChunkSize, ChunkSize, ChunkSize, 1));

    /// <summary>
    /// The level, as triangle meshes like a cooked level's: a floor of 4 m cells (seams to slide over), four pillars,
    /// and a ramp across the border between the workers. Boxes are (centre, half extents, turn about Z).
    /// </summary>
    private static readonly (Vector3 Center, Vector3 Half, f32 Turn)[] LevelBoxes =
    [
        (new Vector3(-16, 5, -16), new Vector3(1, 5, 1), 0),
        (new Vector3(16, 5, -16), new Vector3(1, 5, 1), 0),
        (new Vector3(-16, 5, 16), new Vector3(1, 5, 1), 0),
        (new Vector3(16, 5, 16), new Vector3(1, 5, 1), 0),
        (new Vector3(0, 4, -4), new Vector3(10, 0.5f, 6), 0.35f),
    ];

    private static readonly LevelColliderSet Level = BuildLevel();

    [Fact(Explicit = true)]
    public void Crates_dropped_over_two_workers()
    {
        SceneWorker[] workers =
        [
            new(0, new HyperAreaCoord(new ChunkCoord(-100, -100, -100, 0), new ChunkExtent(100, 200, 200, 1)), Grid, Level),
            new(1, new HyperAreaCoord(new ChunkCoord(0, -100, -100, 0), new ChunkExtent(100, 200, 200, 1)), Grid, Level),
        ];
        // As ManagementClient.SpawnTestEntities: chunks -2..2 at height 5, every 2 m, each worker its part.
        foreach (var worker in workers)
        {
            for (f32 x = -32; x < 32; x += 2)
            for (f32 z = -32; z < 32; z += 2)
                if (worker.Owns(ChunkOf(new Vector3(x, 80, z))))
                    worker.SpawnRotatingBox(new Vector3(x, 80, z));
        }

        // As the game client, with its simulation radius smaller, so the outer crates are only extrapolated (P6).
        var client = new SceneClient(Grid, Level, new Vector3(0, 40, 0), simulationRadius: 40);
        var folder = Path.Combine(AppContext.BaseDirectory, "scenes", nameof(Crates_dropped_over_two_workers));
        Directory.CreateDirectory(folder);
        i32[] snapshots = [60, 120, 200, 300, 500];
        (i32, i32, i32, i32) last = default;
        PhysicsSyncStats marked = default;
        for (var tick = 1; tick <= snapshots[^1]; tick++)
        {
            // As a worker's tick: ChunkSystem (grid, then send) before PhysicsSystem.
            foreach (var worker in workers) client.Receive(worker, worker.World.UpdateGrid());
            foreach (var worker in workers)
            {
                worker.Physics.Step(Dt);
                marked += worker.Physics.LastStep;
            }

            if (tick % 10 == 0) client.Physics.RefreshModes();
            client.Physics.StepAll(Dt);

            if (!snapshots.Contains(tick)) continue;
            output.WriteLine($"  since the last report: {client.Bytes / 1024.0:F0} KiB of components to the client, marked " +
                             $"{marked.Total} (corrections {marked.Corrections}, woke {marked.WokeUp}, impacts {marked.Impacts}, " +
                             $"asleep {marked.FellAsleep}, chunk changes {marked.ChunkChanges})");
            client.Bytes = 0;
            marked = default;
            last = Report(tick, workers, client);
            Render(Path.Combine(folder, $"tick-{tick:D4}.png"), workers, client);
        }

        output.WriteLine($"Images: {folder}");
        // Falling crates are a tick behind on the client, so only the end is compared.
        Assert.Equal((0, 0, 0, 0), last);
    }

    /// <summary>
    /// The editor's drop on flat ground over four workers that meet at the origin, as in the cluster. The crates tumble
    /// over the borders and are handed over (P11): there must always be all of them, each once.
    /// </summary>
    [Fact(Explicit = true)]
    public void Every_crate_over_four_workers_is_accounted_for()
    {
        const f32 chunk = 32, height = 5 * chunk;
        var grid = new SpacialGridInfo(new ChunkCoord((i32)chunk, (i32)chunk, (i32)chunk, 1));
        var level = new LevelColliderSet([new StaticCollider(MeshBox(new Vector3(80, 1, 80)),
            new RigidTransform(new Vector3(0, -1, 0), Quaternion.Identity), SurfaceMaterials.Get(SurfaceMaterial.Stone), "ground")], 0, 0);
        SceneWorker[] workers = [.. new[] { (0, 0), (-100, 0), (-100, -100), (0, -100) }.Select((corner, i) => new SceneWorker(i,
            new HyperAreaCoord(new ChunkCoord(corner.Item1, -100, corner.Item2, 0), new ChunkExtent(100, 200, 100, 1)), grid, level))];
        var spawned = new Dictionary<(i32, EntityId), Vector3>();
        foreach (var worker in workers)
            for (f32 x = -64; x < 64; x += 2)
            for (f32 z = -64; z < 64; z += 2)
                if (worker.Owns(At(new Vector3(x, height, z))))
                    spawned[(worker.Index, worker.SpawnRotatingBox(new Vector3(x, height, z)))] = new Vector3(x, height, z);

        var client = new SceneClient(grid, level);
        var borders = new SceneBorders(workers, grid, client, delay: 1);
        var lastSeen = new Dictionary<EntityId, i32>();
        var longestGap = 0; // in no chunk between two, while a chunk that is sent less often is underway
        var longestStray = new Dictionary<(i32, EntityId), i32>();
        for (var tick = 1; tick <= 550; tick++)
        {
            foreach (var worker in workers) borders.Tick(worker, (u64)tick, Dt);
            foreach (var worker in workers)
            foreach (var stray in worker.World.Strays)
                longestStray[(worker.Index, stray)] = longestStray.GetValueOrDefault((worker.Index, stray)) + 1;
            foreach (var local in client.AllVisible(out _))
            {
                longestGap = Math.Max(longestGap, tick - lastSeen.GetValueOrDefault(local, tick) - 1);
                lastSeen[local] = tick;
            }

            foreach (var worker in workers) worker.Physics.Step(Dt);
            client.Physics.StepAll(Dt);
            client.Corrections.Clear();
        }

        i32 owned = 0, shown = 0, left = 0;
        f32 farthest = 0;
        var locals = new HashSet<EntityId>();
        foreach (var worker in workers)
        foreach (var id in worker.World.Query(worker.World.Spacial))
        {
            owned++;
            var at = worker.World.Position.Get(id).Value;
            if (!worker.Owns(At(at))) left++;
            if (!client.Ids.TryGetValue((worker.Index, id), out var local) || !client.Visible(local) || !locals.Add(local)) continue;
            shown++;
            farthest = Math.Max(farthest, Vector3.Distance(at, client.World.Store<Position>().Get(local).Value));
        }

        client.AllVisible(out var twice);
        var counts = workers.Select(worker => worker.Handover!.Counts).ToArray();
        output.WriteLine($"{spawned.Count} crates: {owned} owned, {shown} shown, {twice} in two chunks, {lastSeen.Count} ever, in no chunk for up to " +
                         $"{longestGap} ticks, {left} not in their owner's region; client off by up to {farthest * 100:F1} cm");
        output.WriteLine($"Handovers: {counts.Sum(c => c.Taken)} taken ({counts.Sum(c => c.Insisted)} insisted), " +
                         $"{counts.Sum(c => c.Disagreed)} disagreed, {counts.Sum(c => c.Late)} late; longest wait outside " +
                         $"{(longestStray.Count == 0 ? 0 : longestStray.Values.Max() * Dt):F2} s, mean {longestStray.Values.DefaultIfEmpty().Average() * Dt:F2} s");
        Assert.Equal((spawned.Count, spawned.Count, spawned.Count, 0, 0), (owned, shown, lastSeen.Count, twice, client.Unreadable));
        Assert.True(longestGap < new ViewSettings().MaxInterval);
        Assert.True(counts.Sum(c => c.Taken) > 100);

        static ChunkCoord At(Vector3 p) => new((i32)MathF.Floor(p.X / chunk), (i32)MathF.Floor(p.Y / chunk), (i32)MathF.Floor(p.Z / chunk), 0);
    }

    private static LevelColliderSet BuildLevel()
    {
        var stone = SurfaceMaterials.Get(SurfaceMaterial.Stone);
        List<StaticCollider> colliders = [new(Floor(128, 32), RigidTransform.Identity, stone, "floor")];
        foreach (var (center, half, turn) in LevelBoxes)
            colliders.Add(new StaticCollider(MeshBox(half), new RigidTransform(center,
                Quaternion.CreateFromAxisAngle(Vector3.UnitZ, turn)), stone, "box"));
        return new LevelColliderSet(colliders, 0, 0);

        static TriangleMeshShape Floor(f32 size, i32 cells)
        {
            var vertices = new List<Vector3>();
            var indices = new List<u32>();
            for (var z = 0; z <= cells; z++)
            for (var x = 0; x <= cells; x++)
                vertices.Add(new Vector3((x / (f32)cells - 0.5f) * size, 0, (z / (f32)cells - 0.5f) * size));
            for (var z = 0; z < cells; z++)
            for (var x = 0; x < cells; x++)
            {
                var a = (u32)(z * (cells + 1) + x);
                var c = a + (u32)cells + 1;
                indices.AddRange([a, c, a + 1, a + 1, c, c + 1]);
            }

            return new TriangleMeshShape(vertices.ToArray(), indices.ToArray());
        }
    }

    internal static TriangleMeshShape MeshBox(Vector3 half)
    {
        var vertices = new Vector3[8];
        for (var i = 0; i < 8; i++)
            vertices[i] = new Vector3((i & 1) != 0 ? half.X : -half.X, (i & 2) != 0 ? half.Y : -half.Y, (i & 4) != 0 ? half.Z : -half.Z);
        return new TriangleMeshShape(vertices,
            [1, 3, 7, 1, 7, 5, 0, 4, 6, 0, 6, 2, 2, 6, 7, 2, 7, 3, 0, 1, 5, 0, 5, 4, 4, 5, 7, 4, 7, 6, 0, 2, 3, 0, 3, 1]);
    }

    private static ChunkCoord ChunkOf(Vector3 position) => new((i32)MathF.Floor(position.X / ChunkSize),
        (i32)MathF.Floor(position.Y / ChunkSize), (i32)MathF.Floor(position.Z / ChunkSize), 0);

    /// <returns>What the client lacks or has wrong, and what sank, which must all stay zero once things rest.</returns>
    private (i32 Missing, i32 Unreadable, i32 Sunk, i32 Awake) Report(i32 tick, SceneWorker[] workers, SceneClient client)
    {
        i32 bodies = 0, awake = 0, outside = 0, sunk = 0, missing = 0, wrong = 0;
        f32 fastest = 0, worstError = 0, worstExtrapolated = 0;
        var extrapolated = 0;
        foreach (var worker in workers)
        {
            awake += worker.Physics.Physics.AwakeCount;
            foreach (var id in worker.World.Query(worker.World.RigidBody))
            {
                bodies++;
                var position = worker.World.Position.Get(id).Value;
                if (!worker.Owns(ChunkOf(position)))
                {
                    outside++; // until handovers (P11) its old worker keeps it and nobody sends it
                    continue;
                }

                if (position.Y < 0.45f || InsideLevelBox(position)) sunk++;
                fastest = MathF.Max(fastest, worker.World.Velocity.Get(id).Linear.Length());
                if (!client.Ids.TryGetValue((worker.Index, id), out var local) || !client.Visible(local))
                {
                    missing++;
                    continue;
                }

                var error = Vector3.Distance(client.World.Store<Position>().Get(local).Value, position);
                worstError = MathF.Max(worstError, error);
                if (error > 0.1f) wrong++;
                if (client.World.Store<PhysicsBody>().TryGet(local, out var copy) && copy.Mode == BodyMode.Extrapolated)
                {
                    extrapolated++;
                    worstExtrapolated = MathF.Max(worstExtrapolated, error);
                }
            }
        }

        output.WriteLine($"tick {tick} ({tick * Dt:F1} s): {bodies} bodies, {awake} awake, fastest {fastest:F1} m/s, " +
                         $"{outside} outside their worker (not sent), {sunk} below 0.45 m | client: {missing} missing, " +
                         $"{wrong} more than 0.1 m off (worst {worstError:F1} m; {extrapolated} extrapolated, worst " +
                         $"{worstExtrapolated:F1} m), {client.Unreadable} unreadable updates");
        return (missing + wrong, client.Unreadable, sunk, awake);
    }

    private static bool InsideLevelBox(Vector3 position)
    {
        foreach (var (center, half, turn) in LevelBoxes)
        {
            var local = Vector3.Transform(position - center, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -turn));
            if (MathF.Abs(local.X) < half.X && MathF.Abs(local.Y) < half.Y && MathF.Abs(local.Z) < half.Z) return true;
        }

        return false;
    }

    /// <summary>
    /// Top row: servers (left; grey is asleep, colour per worker is awake) and client (right) from above at an angle;
    /// bottom row: the same from the side, up to the spawn height.
    /// </summary>
    private static void Render(string path, SceneWorker[] workers, SceneClient client)
    {
        const i32 panel = 700;
        var image = new SceneImage(panel * 2, panel * 2);
        Vector3 angled = new(-0.6f, -0.8f, -0.9f), side = new(0, 0, -1);
        u32[] colors = [SceneImage.Rgb(214, 170, 110), SceneImage.Rgb(120, 170, 220)];
        var asleep = SceneImage.Rgb(120, 120, 120);

        for (var view = 0; view < 2; view++)
        {
            var direction = view == 0 ? angled : side;
            var halfWidth = view == 0 ? 48f : 46f;
            var center = view == 0 ? new Vector3(0, 4, 0) : new Vector3(0, 40, 0); // the side view shows the fall

            image.Panel(0, view * panel, panel, panel, center, direction, Vector3.UnitY, halfWidth,
                SceneImage.Rgb(30, 30, 36));
            Ground(image);
            foreach (var worker in workers)
            {
                var world = worker.World;
                foreach (var id in world.Query(world.RigidBody))
                {
                    var awake = world.PhysicsBody.TryGet(id, out var link) &&
                                worker.Physics.Physics.Get(link.Body).IsAwake;
                    image.Box(world.Position.Get(id).Value, world.Rotation.Get(id).Value,
                        world.RigidBody.Get(id).Size * world.Scale.Get(id).Value,
                        awake ? colors[worker.Index] : asleep);
                }
            }

            image.Marker(0, SceneImage.Rgb(255, 255, 255)); // server panels have one white mark

            image.Panel(panel, view * panel, panel, panel, center, direction, Vector3.UnitY, halfWidth,
                SceneImage.Rgb(36, 30, 30));
            Ground(image);
            foreach (var (key, local) in client.Ids)
            {
                if (!client.Visible(local)) continue;
                var scale = client.World.Store<Scale>().TryGet(local, out var s) ? s.Value : Vector3.One;
                image.Box(client.World.Store<Position>().Get(local).Value,
                    client.World.Store<Rotation>().TryGet(local, out var r) ? r.Value : Quaternion.Identity,
                    scale * 0.5f, colors[key.Server]);
            }

            image.Marker(0, SceneImage.Rgb(255, 80, 80)); // client panels have a red one
            image.Marker(1, SceneImage.Rgb(255, 80, 80));
        }

        image.Save(path);
    }

    /// <summary>The floor at y = 0 with chunk lines, the border between the workers in red, and the level's boxes.</summary>
    private static void Ground(SceneImage image)
    {
        foreach (var (center, half, turn) in LevelBoxes)
            image.Box(center, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, turn), half, SceneImage.Rgb(96, 104, 90));
        const f32 extent = 64;
        image.Quad(new Vector3(-extent, 0, -extent), new Vector3(-extent, 0, extent), new Vector3(extent, 0, extent),
            new Vector3(extent, 0, -extent), SceneImage.Rgb(70, 72, 70));
        for (var line = -extent; line <= extent; line += ChunkSize)
        {
            var color = line == 0 ? SceneImage.Rgb(220, 60, 60) : SceneImage.Rgb(95, 98, 95);
            image.Line(new Vector3(line, 0, -extent), new Vector3(line, 0, extent), color);
            if (line != 0) image.Line(new Vector3(-extent, 0, line), new Vector3(extent, 0, line), color);
        }
    }
}
