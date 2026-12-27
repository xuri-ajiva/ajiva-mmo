using System.Diagnostics;
using System.Security.Cryptography;
using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using Engine.Common.Core.SpacialPartitioning;
using Xunit;

namespace Tests.Server.Scenes;

/// <summary>
/// Two layers of crates dropped onto the level physics-test over four workers in lockstep, as in a live cluster, where
/// one ended up inside the ground: with 60 ticks between, it lost its contact with it (RestingContactTests). Prints a
/// hash of where everything ended; it is the same in every run and process until the physics changes. For looking, not
/// for every test run.
/// </summary>
public sealed class TestLevelScene(ITestOutputHelper output)
{
    private const f32 Dt = 0.02f;

    /// <summary>The solid boxes of physics-test.level.json: centre, size, pitch in degrees.</summary>
    private static readonly (Vector3 Center, Vector3 Size, f32 Pitch)[] Boxes =
    [
        (new Vector3(0f, -1f, 0f), new Vector3(160f, 2f, 160f), 0f),
        (new Vector3(-14f, 1.311f, 19.86f), new Vector3(8f, 0.5f, 12f), -15f),
        (new Vector3(-26f, 2.783f, 19.321f), new Vector3(8f, 0.5f, 12f), -30f),
        (new Vector3(-38f, 4.066f, 18.419f), new Vector3(8f, 0.5f, 12f), -45f),
        (new Vector3(-14f, 0.125f, -12.0f), new Vector3(6f, 0.25f, 0.5f), 0f),
        (new Vector3(-14f, 0.25f, -12.5f), new Vector3(6f, 0.5f, 0.5f), 0f),
        (new Vector3(-14f, 0.375f, -13.0f), new Vector3(6f, 0.75f, 0.5f), 0f),
        (new Vector3(-14f, 0.5f, -13.5f), new Vector3(6f, 1.0f, 0.5f), 0f),
        (new Vector3(-14f, 0.625f, -14.0f), new Vector3(6f, 1.25f, 0.5f), 0f),
        (new Vector3(-14f, 0.75f, -14.5f), new Vector3(6f, 1.5f, 0.5f), 0f),
        (new Vector3(-14f, 0.875f, -15.0f), new Vector3(6f, 1.75f, 0.5f), 0f),
        (new Vector3(-14f, 1.0f, -15.5f), new Vector3(6f, 2.0f, 0.5f), 0f),
        (new Vector3(-28f, 1.5f, -16f), new Vector3(8f, 3f, 0.5f), 0f),
        (new Vector3(-28f, 1.5f, -26f), new Vector3(8f, 3f, 0.1f), 0f),
        (new Vector3(26f, 2.75f, -26f), new Vector3(16f, 0.5f, 16f), 0f),
        (new Vector3(19f, 1.25f, -19f), new Vector3(0.8f, 2.5f, 0.8f), 0f),
        (new Vector3(33f, 1.25f, -19f), new Vector3(0.8f, 2.5f, 0.8f), 0f),
        (new Vector3(19f, 1.25f, -33f), new Vector3(0.8f, 2.5f, 0.8f), 0f),
        (new Vector3(33f, 1.25f, -33f), new Vector3(0.8f, 2.5f, 0.8f), 0f),
        (new Vector3(10f, 2f, -10f), new Vector3(0.6f, 4f, 0.6f), 0f),
        (new Vector3(13f, 2f, -10f), new Vector3(0.6f, 4f, 0.6f), 0f),
        (new Vector3(16f, 2f, -10f), new Vector3(0.6f, 4f, 0.6f), 0f),
    ];

    /// <param name="between">Ticks from the high layer to the low one; every number is another pile-up.</param>
    [Theory(Explicit = true)]
    [InlineData(60)]
    [InlineData(63)]
    [InlineData(66)]
    [InlineData(69)]
    public void Crates_stay_above_the_ground(i32 between)
    {
        var grid = new SpacialGridInfo(new ChunkCoord(32, 32, 32, 1));
        var stone = SurfaceMaterials.Get(SurfaceMaterial.Stone);
        var level = new LevelColliderSet([.. Boxes.Select(box => new StaticCollider(CrateDropScene.MeshBox(box.Size / 2),
            new RigidTransform(box.Center, Quaternion.CreateFromAxisAngle(Vector3.UnitX, box.Pitch * MathF.PI / 180)), stone, "box"))], 0, 0);
        SceneWorker[] workers = [.. new[] { (0, 0), (-100, 0), (-100, -100), (0, -100) }.Select((corner, i) => new SceneWorker(i,
            new HyperAreaCoord(new ChunkCoord(corner.Item1, -100, corner.Item2, 0), new ChunkExtent(100, 200, 100, 1)), grid, level))];
        var borders = new SceneBorders(workers, grid, null, delay: 1);
        var clock = Stopwatch.StartNew();
        var spawned = Drop(64, 160, 2);
        var last = new Dictionary<(i32, EntityId), Vector3>();
        var sunk = new HashSet<(i32, EntityId)>();
        for (var tick = 1; tick <= 700; tick++)
        {
            if (tick == between) spawned += Drop(32, 32, 1.2f);
            foreach (var worker in workers) borders.Tick(worker, (u64)tick, Dt);
            Parallel.ForEach(workers, worker => worker.Physics.Step(Dt));
            foreach (var worker in workers)
            foreach (var id in worker.World.Query(worker.World.Spacial))
            {
                var (key, at) = ((worker.Index, id), worker.World.Position.Get(id).Value);
                if (at.Y < 0.2f && MathF.Max(MathF.Abs(at.X), MathF.Abs(at.Z)) < 79 && sunk.Add(key))
                    output.WriteLine($"{between}: tick {tick}, worker {worker.Index} {id} sinks at {at:F3}, before {last.GetValueOrDefault(key):F3}, " +
                                     $"going {worker.World.Velocity.Get(id).Linear:F2}, mirrors there {worker.Handover!.MirrorCount}");
                last[key] = at;
            }
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        i32 count = 0, below = 0;
        foreach (var worker in workers)
        foreach (var id in worker.World.Query(worker.World.Spacial))
        {
            var (at, turned) = (worker.World.Position.Get(id).Value, worker.World.Rotation.Get(id).Value);
            hash.AppendData(MemoryMarshal.AsBytes([at]));
            hash.AppendData(MemoryMarshal.AsBytes([turned]));
            count++;
            if (at.Y < 0.4f && MathF.Max(MathF.Abs(at.X), MathF.Abs(at.Z)) < 79) below++;
        }

        output.WriteLine($"{between}: {count} of {spawned} crates, {below} below the ground, state {Convert.ToHexString(hash.GetHashAndReset())[..16]}, {clock.Elapsed.TotalSeconds:F0} s");
        Assert.Equal(spawned, count);
        Assert.Equal(0, below);

        i32 Drop(f32 half, f32 height, f32 spacing)
        {
            var dropped = 0;
            foreach (var worker in workers)
            {
                var (x0, z0) = (worker.Area.Min.X < 0 ? -half : 0, worker.Area.Min.Z < 0 ? -half : 0);
                for (var x = x0; x < x0 + half; x += spacing)
                for (var z = z0; z < z0 + half; z += spacing, dropped++)
                    worker.SpawnRotatingBox(new Vector3(x, height, z));
            }

            return dropped;
        }
    }
}
