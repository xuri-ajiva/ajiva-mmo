using System.Diagnostics.Metrics;
using System.Numerics;
using System.Runtime.InteropServices;
using Common.Assets;
using Common.Ecs;
using Common.Physics;
using Common.SpacialPartitioning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Server.Common.Core;
using Server.Common.SpacialPartitioning;
using Server.Core;
using Server.Systems;
using Server.Visibility;
using Xunit;

namespace Server.Tests.Scenes;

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
        Worker[] workers =
        [
            new(0, new HyperAreaCoord(new ChunkCoord(-100, -100, -100, 0), new ChunkExtent(100, 200, 200, 1))),
            new(1, new HyperAreaCoord(new ChunkCoord(0, -100, -100, 0), new ChunkExtent(100, 200, 200, 1))),
        ];
        // As ManagementClient.SpawnTestEntities: chunks -2..2 at height 5, every 2 m, each worker its part.
        foreach (var worker in workers)
        {
            for (f32 x = -32; x < 32; x += 2)
            for (f32 z = -32; z < 32; z += 2)
                if (worker.Owns(ChunkOf(new Vector3(x, 80, z))))
                    worker.SpawnRotatingBox(new Vector3(x, 80, z));
        }

        var client = new MergingClient();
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

        static TriangleMeshShape MeshBox(Vector3 half)
        {
            var vertices = new Vector3[8];
            for (var i = 0; i < 8; i++)
                vertices[i] = new Vector3((i & 1) != 0 ? half.X : -half.X, (i & 2) != 0 ? half.Y : -half.Y, (i & 4) != 0 ? half.Z : -half.Z);
            return new TriangleMeshShape(vertices,
                [1, 3, 7, 1, 7, 5, 0, 4, 6, 0, 6, 2, 2, 6, 7, 2, 7, 3, 0, 1, 5, 0, 5, 4, 4, 5, 7, 4, 7, 6, 0, 2, 3, 0, 3, 1]);
        }
    }

    private static ChunkCoord ChunkOf(Vector3 position) => new((i32)MathF.Floor(position.X / ChunkSize),
        (i32)MathF.Floor(position.Y / ChunkSize), (i32)MathF.Floor(position.Z / ChunkSize), 0);

    /// <returns>What the client lacks or has wrong, and what sank, which must all stay zero once things rest.</returns>
    private (i32 Missing, i32 Unreadable, i32 Sunk, i32 Awake) Report(i32 tick, Worker[] workers, MergingClient client)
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
    private static void Render(string path, Worker[] workers, MergingClient client)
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

    private sealed class Worker
    {
        public readonly i32 Index;
        public readonly HyperAreaCoord Area;
        public readonly NServerEcs World;
        public readonly PhysicsSystem Physics;
        public readonly ChunkVisibility Visibility = new();
        public readonly ChunkViewer Viewer = new(); // a player at the origin, which sees the whole scene

        public Worker(i32 index, HyperAreaCoord area)
        {
            Index = index;
            Area = area;
            var metrics = new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>();
            World = new NServerEcs(new ServerMetrics(metrics));
            World.Reset(Grid);
            Physics = new PhysicsSystem(World, new GameServerInstanceConfig
            {
                GridInfo = Grid,
                InitialRegion = new RegionAssignment(new ServerId((u16)(index + 1)), area, 0),
            }, NullLogger<PhysicsSystem>.Instance);
            Physics.UseLevel(Level);
        }

        public bool Owns(ChunkCoord chunk) =>
            chunk.X >= Area.Min.X && chunk.X < Area.Max.X && chunk.Y >= Area.Min.Y && chunk.Y < Area.Max.Y &&
            chunk.Z >= Area.Min.Z && chunk.Z < Area.Max.Z;

        /// <summary>The components the rotating-box prefab spawns with.</summary>
        public void SpawnRotatingBox(Vector3 at)
        {
            var id = World.CreateEntity(World.GroupAt(at));
            World.Position.Set(id, new Position(at));
            World.Rotation.Set(id, new Rotation(Quaternion.Identity));
            World.Scale.Set(id, new Scale { Value = Vector3.One });
            World.Velocity.Set(id, new Velocity { Angular = Vector3.UnitZ });
            World.RigidBody.Set(id, new RigidBody
            {
                Type = BodyType.Dynamic, Shape = ColliderShape.Box, Size = new Vector3(0.5f),
                Material = SurfaceMaterial.Wood,
            });
            World.Place(id);
        }
    }

    /// <summary>
    /// Takes chunk streams from several workers into one grid, as ClientGameLogic does: a chunk is one member list
    /// whoever sends it, a full load replaces it, and components are read for the members in order. Each worker plans
    /// its deliveries with <see cref="ChunkVisibility"/> as ChunkSystem does.
    /// </summary>
    private sealed class MergingClient
    {
        public readonly EcsWorld World = new(EcsSide.Client);

        /// <summary>The client runs the same physics on what it has, as the game client does.</summary>
        public readonly EcsPhysics Physics;

        public MergingClient()
        {
            // As the game client, with its simulation radius smaller, so the outer crates are only extrapolated (P6).
            Physics = new EcsPhysics(World, World.DeletedBodies, NullLogger.Instance)
            {
                HoldBodiesAtRest = true, Focus = new Vector3(0, 40, 0), SimulationRadius = 40,
            };
            Physics.SetStaticWorld(Level.Colliders);
        }
        public readonly Dictionary<(i32 Server, EntityId Entity), EntityId> Ids = [];
        public i32 Unreadable;

        /// <summary>Component bytes received since the last report.</summary>
        public i64 Bytes;

        private readonly Dictionary<ChunkCoord, List<EntityId>> _chunks = [];
        private readonly ChunkUpdate _update = new();

        public bool Visible(EntityId local)
        {
            foreach (var members in _chunks.Values)
                if (members.Contains(local)) return true;
            return false;
        }

        public void Receive(Worker worker, u32 version)
        {
            var (server, world) = (worker.Index, worker.World);
            Func<EntityId, ChunkCoord> chunkOf = id => world.Spacial.Get(id).CurrentChunk;
            worker.Visibility.Plan(world.Grid, [worker.Viewer], version, worker.Area);
            foreach (var index in worker.Viewer.Deliveries)
            {
                var (coord, chunk, seen, _) = worker.Visibility.Deliveries[index];
                _update.Build(world, Grid, coord, chunk, seen, chunkOf);

                if (!_chunks.TryGetValue(coord, out var members)) _chunks[coord] = members = [];
                if (seen == ChunkUpdate.NothingSeen) members.Clear();
                foreach (var entity in _update.Removed.Concat(_update.Moved))
                    if (Ids.TryGetValue((server, entity), out var local)) members.Remove(local);
                foreach (var entity in _update.Added)
                {
                    if (!Ids.TryGetValue((server, entity), out var local))
                        Ids[(server, entity)] = local = World.CreateEntity();
                    members.Add(local);
                }

                Bytes += _update.Components.Count;
                try
                {
                    EntityColumns.Read(CollectionsMarshal.AsSpan(_update.Components), World,
                        CollectionsMarshal.AsSpan(members), ComponentSync.Clients, WireFrame.ForChunk(coord, Grid));
                }
                catch (InvalidDataException)
                {
                    Unreadable++; // the game client logs these and drops the update
                }
            }
        }
    }
}
