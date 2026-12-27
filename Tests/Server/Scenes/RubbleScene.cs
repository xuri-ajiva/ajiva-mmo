using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Server.Core.SpacialPartitioning;
using Xunit;

namespace Tests.Server.Scenes;

/// <summary>
/// A block house shot to pieces on one worker, with a client that gets it through the chunk stream a tick late and
/// runs its own physics, as the game does. Counts what a player would call jumping: loose parts that are thrown up out
/// of rest on the server, and moves on the client that its velocities don't explain. For looking, not for every run.
/// </summary>
public sealed class RubbleScene(ITestOutputHelper output)
{
    private const f32 Dt = 0.02f; // Engine/Server/ClusterManager/appsettings.json
    private const i32 Latency = 1;
    private static readonly SpacialGridInfo Grid = new(new ChunkCoord(16, 16, 16, 1));

    [Fact(Explicit = true)]
    public void House_shot_to_rubble()
    {
        // Each place falls apart another way. In 13 of 204 a piece hopped once or went on rocking (2026-12-21), so one or
        // two are expected here; more than five would mean the physics got worse.
        var restless = 0;
        for (var i = 0; i < 24; i++)
        {
            var at = new Vector3(8 + i * 0.37f, 0, 8 - i * 0.23f);
            var calm = i % 2 == 0
                ? Run("mesh floor", at, [new StaticCollider(MeshFloor(80, 20), RigidTransform.Identity, Stone, "floor")])
                : Run("hull floor", at, [new StaticCollider(ConvexHull.Box(new Vector3(40, 1, 40)),
                    new RigidTransform(new Vector3(0, -1, 0), Quaternion.Identity), Stone, "floor")]);
            if (!calm) restless++;
        }

        output.WriteLine($"{restless} of 24 houses had a piece that hopped or never came to rest");
        Assert.InRange(restless, 0, 5);
    }

    /// <summary>The same in the real level: on the courtyard floor, among cloth, plinths and braziers, and on the tiled roof.</summary>
    [Fact(Explicit = true)]
    public void House_shot_to_rubble_in_Sponzas_courtyard() => RunInSponza("courtyard", new Vector3(1, 1, 0));

    [Fact(Explicit = true)]
    public void House_shot_to_rubble_on_Sponzas_roof() => RunInSponza("roof", new Vector3(0, 30, 8));

    private void RunInSponza(string name, Vector3 above)
    {
        var sponza = LoadObj("Data/Content/SponzaAtrium/sponza.obj", 0.01f);
        Run(name, OnTop(sponza, above), sponza, plain: false);
    }

    private static Vector3 OnTop(List<StaticCollider> level, Vector3 from)
    {
        var world = new PhysicsWorld();
        foreach (var collider in level) world.CreateBody(new BodyDesc(collider.Shape) { Type = BodyType.Static });
        return world.RayCast(from, -Vector3.UnitY, 100)!.Value.Point;
    }

    /// <summary>Every group of an OBJ as one triangle mesh, polygons as fans.</summary>
    private static List<StaticCollider> LoadObj(string path, f32 scale)
    {
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, path))) folder = Path.GetDirectoryName(folder)!;
        var positions = new List<Vector3>();
        var vertices = new List<Vector3>();
        var indices = new List<u32>();
        var used = new Dictionary<i32, u32>();
        var colliders = new List<StaticCollider>();
        foreach (var line in File.ReadLines(Path.Combine(folder, path)))
        {
            var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) continue;
            if (words[0] == "v") positions.Add(new Vector3(Number(words[1]), Number(words[2]), Number(words[3])) * scale);
            else if (words[0] == "g") Close();
            else if (words[0] == "f")
            {
                var corners = words[1..].Select(word => Vertex(i32.Parse(word.Split('/')[0]))).ToArray();
                for (var i = 1; i + 1 < corners.Length; i++) indices.AddRange([corners[0], corners[i], corners[i + 1]]);
            }
        }

        Close();
        return colliders;

        static f32 Number(string text) => f32.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

        u32 Vertex(i32 index)
        {
            if (index < 0) index += positions.Count + 1;
            if (used.TryGetValue(index, out var vertex)) return vertex;
            vertices.Add(positions[index - 1]);
            return used[index] = (u32)vertices.Count - 1;
        }

        void Close()
        {
            if (indices.Count > 0)
                colliders.Add(new StaticCollider(new TriangleMeshShape(vertices.ToArray(), indices.ToArray()), RigidTransform.Identity, Stone, "obj"));
            vertices.Clear();
            indices.Clear();
            used.Clear();
        }
    }

    private static PhysicsMaterial Stone => SurfaceMaterials.Get(SurfaceMaterial.Stone);

    /// <returns>Whether the rubble came to rest and nothing hopped. Fails if it sank or a client shows something else.</returns>
    private bool Run(string name, Vector3 at, List<StaticCollider> colliders, bool plain = true)
    {
        var level = new LevelColliderSet(colliders, 0, 0);
        var worker = new SceneWorker(0, new HyperAreaCoord(new ChunkCoord(-100, -100, -100, 0), new ChunkExtent(200, 200, 200, 1)), Grid, level);
        var client = new SceneClient(Grid, level);
        var onServer = new Destructibles(worker.World, worker.Physics.Physics, id => id.Entity);
        worker.Physics.Shapes = onServer;
        var onClient = new Destructibles(client.World, client.Physics.Physics,
            id => client.Ids.GetValueOrDefault((0, id.Entity), EntityId.Invalid));
        client.Physics.Shapes = onClient;

        var house = SpawnHouse(worker, at);
        var shots = Shots(at);
        var parts = new List<EntityId>();
        var arriving = new Queue<List<Action>>();
        var drawn = new Dictionary<EntityId, (Vector3 Position, f32 Speed)>();
        var speeds = new Dictionary<EntityId, f32>();
        i32 pops = 0, jumps5 = 0, jumps25 = 0, lastAwake = 0;
        f32 worstPop = 0, worstJump = 0;
        var log = new List<string>();
        var smoothing = new PoseSmoothing();
        var shownAt = new Dictionary<EntityId, Vector3>();
        i32 corrections = 0, shown5 = 0, shown25 = 0;
        f32 worstShown = 0;
        const i32 ticks = 900;
        var time = System.Diagnostics.Stopwatch.StartNew();
        for (var tick = 1; tick <= ticks; tick++)
        {
            var sent = new List<Action>();
            if (tick % 50 == 0 && tick / 50 <= shots.Length)
            {
                onServer.Sync();
                var tool = onServer.ToLocal(house, shots[tick / 50 - 1]);
                var cut = onServer.Cut(house, tool);
                if (cut.Changed)
                {
                    worker.World.Store<Destructible>().Edit(house).Cuts = onServer.States[house].Cuts;
                    for (var g = cut.FirstGroup; g < cut.FirstGroup + cut.Loose; g++) parts.Add(SpawnLoose(worker, onServer, house, (u16)g));
                    sent.Add(() =>
                    {
                        onClient.Sync();
                        var same = onClient.Cut(client.Ids[(0, house)], tool);
                        Assert.Equal((cut.Added, cut.Loose), (same.Added, same.Loose));
                    });
                }
            }

            sent.AddRange(client.Send(worker, worker.World.UpdateGrid()));
            arriving.Enqueue(sent);
            onServer.Sync();
            worker.Physics.Step(Dt);

            foreach (var part in parts)
            {
                var v = worker.World.Velocity.Get(part).Linear;
                var before = speeds.GetValueOrDefault(part, 100);
                if (before < 0.5f && v.Y > 1.5f)
                {
                    pops++;
                    worstPop = MathF.Max(worstPop, v.Y);
                    if (log.Count < 12) log.Add($"    tick {tick}: part {part.Index} popped from {before:F2} to {v:F1} m/s");
                }

                speeds[part] = v.Length();
            }

            if (worker.Physics.Physics.AwakeCount > 0) lastAwake = tick;

            if (arriving.Count > Latency)
            {
                foreach (var take in arriving.Dequeue()) take();
                client.Physics.Lead = Latency * Dt;
                onClient.Sync();
                var shapeless = new List<EntityId>();
                foreach (var entity in client.World.Query(client.World.Store<LoosePart>()))
                    if (!client.World.Store<PhysicsBody>().Has(entity) && onClient.ShapeOf(entity) is not null) shapeless.Add(entity);
                foreach (var entity in shapeless) client.Physics.RebuildBody(entity);

                if (tick % 10 == 0) client.Physics.RefreshModes();
                client.Physics.StepAll(Dt);
                corrections += client.Corrections.Count;
                smoothing.Update(client.Corrections, Dt);
                foreach (var entity in client.World.Query(client.World.Store<LoosePart>()))
                {
                    var here = client.World.Store<Position>().Get(entity).Value;
                    var speed = client.World.Store<Velocity>().Get(entity).Linear.Length();
                    if (drawn.TryGetValue(entity, out var last))
                    {
                        var jump = Vector3.Distance(here, last.Position) - MathF.Max(speed, last.Speed) * Dt;
                        if (jump > 0.05f) jumps5++;
                        if (jump > 0.25f) jumps25++;
                        worstJump = MathF.Max(worstJump, jump);
                    }

                    var body = new RigidTransform(here, client.World.Store<Rotation>().Get(entity).Value);
                    var shown = smoothing.Shown(entity, body).Position;
                    if (shownAt.TryGetValue(entity, out var lastShown))
                    {
                        var jump = Vector3.Distance(shown, lastShown) - MathF.Max(speed, last.Speed) * Dt;
                        if (jump > 0.05f) shown5++;
                        if (jump > 0.25f) shown25++;
                        worstShown = MathF.Max(worstShown, jump);
                    }

                    shownAt[entity] = shown;
                    drawn[entity] = (here, speed);
                }
            }
        }

        f32 worstError = 0;
        var off = 0;
        foreach (var part in parts)
        {
            var error = Vector3.Distance(worker.World.Position.Get(part).Value,
                client.World.Store<Position>().Get(client.Ids[(0, part)]).Value);
            worstError = MathF.Max(worstError, error);
            if (error > 0.05f) off++;
        }

        var sunk = parts.Count(part => worker.World.Position.Get(part).Value.Y < at.Y - 0.05f);
        output.WriteLine($"{name} at {at:F1}: {parts.Count} loose parts; server: {pops} pops (worst {worstPop:F1} m/s), {sunk} below the house's base, last awake at " +
                         $"{lastAwake * Dt:F1} s of {ticks * Dt:F0} ({worker.Physics.Physics.AwakeCount} still awake), {time.Elapsed.TotalSeconds:F1} s to run | client: " +
                         $"{jumps5} jumps over 5 cm, {jumps25} over 25 cm, worst {worstJump:F2} m; drawn {shown5}, {shown25}, worst {worstShown:F2} m; {corrections} corrections, {client.Bytes / 1024} KiB; at the end {off} off by over 5 cm, worst {worstError:F2} m");
        foreach (var line in log) output.WriteLine(line);
        if (plain) Assert.Equal((0, 0), (sunk, shown25)); // Sponza's ornaments still shake a pile
        return (pops, shown5, off, worker.Physics.Physics.AwakeCount) == (0, 0, 0, 0);
    }

    /// <summary>Holes through all walls and three slices: most of the house ends as rubble.</summary>
    private static CutTool[] Shots(Vector3 at) =>
    [
        Beam(at + new Vector3(0, 1.5f, 0), Vector3.UnitZ, 0.5f),
        Beam(at + new Vector3(0, 1.4f, 1), Vector3.UnitX, 0.6f),
        Plane(at + new Vector3(0, 2.4f, 0), new Vector3(0.45f, 1, 0)),
        Beam(at + new Vector3(-2, 1.3f, 0), Vector3.Normalize(new Vector3(0.3f, 0, 1)), 0.7f),
        Plane(at + new Vector3(0, 1.8f, 0), new Vector3(-0.2f, 1, 0.3f)),
        Beam(at + new Vector3(1.5f, 1.2f, 0), Vector3.UnitZ, 0.8f),
        Plane(at + new Vector3(0, 1.2f, 0), new Vector3(0.1f, 1, -0.25f)),
    ];

    private static CutTool Beam(Vector3 through, Vector3 direction, f32 radius) => new(CutToolKind.Beam, through, direction * 8, radius);
    private static CutTool Plane(Vector3 through, Vector3 normal) => new(CutToolKind.Plane, through, Vector3.Normalize(normal), 0);

    private static EntityId SpawnHouse(SceneWorker worker, Vector3 at)
    {
        var world = worker.World;
        var entity = world.CreateEntity(world.GroupAt(at));
        world.Position.Set(entity, new Position(at));
        world.Rotation.Set(entity, new Rotation(Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.3f)));
        world.Scale.Set(entity, new Scale { Value = Vector3.One });
        world.Store<Destructible>().Set(entity, new Destructible
        {
            Shape = DestructibleShape.BlockHouse, Width = 6, Depth = 6, Rows = 3, Material = SurfaceMaterial.Stone,
        });
        world.Place(entity);
        return entity;
    }

    /// <summary>As StructureSystem.SpawnLoose.</summary>
    private static EntityId SpawnLoose(SceneWorker worker, Destructibles destructibles, EntityId house, u16 group)
    {
        var world = worker.World;
        var frame = destructibles.FrameOf(house);
        var at = frame.Apply(destructibles.States[house].LooseCenters[group]);
        var entity = world.CreateEntity(world.GroupAt(at));
        world.Position.Set(entity, new Position(at));
        world.Rotation.Set(entity, new Rotation(frame.Rotation));
        world.Scale.Set(entity, new Scale { Value = Vector3.One });
        world.Velocity.Set(entity, new Velocity());
        world.RigidBody.Set(entity, new RigidBody
        {
            Type = BodyType.Dynamic, Shape = ColliderShape.Pieces, Material = SurfaceMaterial.Stone,
        });
        world.Store<LoosePart>().Set(entity, new LoosePart { Structure = new NetEntId(new ServerId(1), house), Group = group });
        world.Place(entity);
        return entity;
    }

    private static TriangleMeshShape MeshFloor(f32 size, i32 cells)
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
