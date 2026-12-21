using System.Numerics;
using Common.Assets;
using Common.Physics;
using MemoryPack;
using Microsoft.Extensions.Logging.Abstractions;
using Server.Common.Assets.Cooking;
using Xunit;

namespace Common.Tests.Physics;

/// <summary>A cooked level's collision blob, through <see cref="LevelColliders"/>, into a physics world.</summary>
public sealed class LevelColliderTests
{
    [Fact]
    public void Cooked_level_geometry_becomes_static_meshes_bodies_rest_on()
    {
        var root = Path.Combine(Path.GetTempPath(), "ajiva-level-physics-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (session, data) = Cook(root, """
                {
                  "assets": { "cube": "../Props/cube.obj" },
                  "physicsMaterials": { "ice": { "friction": 0, "restitution": 0 } },
                  "nodes": [
                    { "name": "Floor", "position": [0, -0.5, 0], "scale": [40, 1, 40], "mesh": "@cube#mesh/Cube", "material": "@cube#material/Grey" },
                    { "name": "FarFloor", "position": [0, -0.5, 100], "scale": [40, 1, 40], "mesh": "@cube#mesh/Cube", "material": "@cube#material/Grey" },
                    { "name": "Ramp", "position": [10, 2, 0], "rotation": [0, 0, 20], "scale": [6, 0.5, 6], "mesh": "@cube#mesh/Cube",
                      "material": "@cube#material/Grey", "physics": { "body": "static", "material": "ice" } },
                    { "name": "Loose", "position": [-10, 5, 0], "mesh": "@cube#mesh/Cube", "material": "@cube#material/Grey",
                      "physics": { "body": "dynamic" } }
                  ]
                }
                """);

            var all = LevelColliders.Build(data, id => MeshBlob(session, id));
            Assert.Equal(3, all.Colliders.Count); // the loose one is an entity
            Assert.Equal(0, all.Skipped);
            Assert.Same(all.Colliders[0].Shape, all.Colliders[1].Shape); // same mesh and scale: one shape
            Assert.NotSame(all.Colliders[0].Shape, all.Colliders[2].Shape);
            Assert.Equal(0, all.Colliders[2].Material.Friction);

            var near = LevelColliders.Build(data, id => MeshBlob(session, id), (min, max) => min.Z < 50);
            Assert.Equal(2, near.Colliders.Count);
            Assert.Equal(1, near.Skipped);

            var world = new PhysicsWorld();
            foreach (var c in near.Colliders)
                world.CreateBody(new BodyDesc(c.Shape)
                {
                    Type = BodyType.Static, Position = c.Transform.Position, Rotation = c.Transform.Rotation, Material = c.Material,
                });
            var dropped = world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f))) { Position = new Vector3(0, 3, 0) });
            var slope = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 9);
            var onRamp = new Vector3(10, 2, 0) + Vector3.Transform(new Vector3(0, 0.25f + 0.5f, 0), slope);
            var slider = world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f))) { Position = onRamp, Rotation = slope });

            PhysicsWorldTests.Run(world, 1.5f);

            Assert.Equal(0.5f, world.Get(dropped).Origin.Y, 0.02f);
            Assert.True(Vector3.Distance(onRamp, world.Get(slider).Origin) > 1,
                $"box on the icy ramp moved {Vector3.Distance(onRamp, world.Get(slider).Origin)} m");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static (CookSession Session, LevelCollisionData Data) Cook(string root, string levelJson)
    {
        var project = Path.Combine(root, "GameData");
        var levels = Path.Combine(project, "Levels");
        var props = Path.Combine(project, "Props");
        Directory.CreateDirectory(levels);
        Directory.CreateDirectory(props);
        File.WriteAllText(Path.Combine(project, AssetProject.FileName), """{ "name": "physics-test", "tags": {} }""");
        File.WriteAllLines(Path.Combine(props, "cube.mtl"), ["newmtl Grey", "Kd 0.5 0.5 0.5"]);
        File.WriteAllText(Path.Combine(props, "cube.obj"), """
            mtllib cube.mtl
            o Cube
            v -0.5 -0.5 -0.5
            v 0.5 -0.5 -0.5
            v 0.5 0.5 -0.5
            v -0.5 0.5 -0.5
            v -0.5 -0.5 0.5
            v 0.5 -0.5 0.5
            v 0.5 0.5 0.5
            v -0.5 0.5 0.5
            vn 0 0 -1
            vn 0 0 1
            vn -1 0 0
            vn 1 0 0
            vn 0 -1 0
            vn 0 1 0
            usemtl Grey
            f 1//1 4//1 3//1 2//1
            f 5//2 6//2 7//2 8//2
            f 1//3 5//3 8//3 4//3
            f 2//4 3//4 7//4 6//4
            f 1//5 2//5 6//5 5//5
            f 4//6 8//6 7//6 3//6
            """);
        var levelPath = Path.Combine(levels, "yard.level.json");
        File.WriteAllText(levelPath, levelJson);

        var layout = new VertexLayout(60,
        [
            new("Position", VertexElementFormat.Float32x3, 0),
            new("Tex0Coord", VertexElementFormat.Float32x2, 12),
            new("Tex1Coord", VertexElementFormat.Float32x2, 20),
            new("Normal", VertexElementFormat.Float32x3, 28),
            new("Tangent", VertexElementFormat.Float32x4, 44),
        ]);
        var session = new CookSession(new MemoryBlobStore());
        var models = new ModelSources(session, new SourceFiles(project), null, new ModelCookOptions("", layout), NullLogger.Instance);
        var tags = AssetProject.FindUpwards(levels, project)!.Tags;
        var cooker = new LevelCooker(session, new Dictionary<AssetId, AssetType>(), models, tags, false, NullLogger.Instance);
        var id = cooker.Cook(levelPath, "yard");
        var level = session.Entries.Single(entry => entry.Id == id);
        return (session, MemoryPackSerializer.Deserialize<LevelCollisionData>(Read(session, level))!);
    }

    private static u8[]? MeshBlob(CookSession session, AssetId id) =>
        session.Entries.SingleOrDefault(entry => entry.Id == id) is { } mesh && mesh.Blobs.Any(b => b.Channel == AssetChannels.Collision)
            ? Read(session, mesh)
            : null;

    private static u8[] Read(CookSession session, AssetEntry entry)
    {
        var blob = entry.Blobs.Single(b => b.Channel == AssetChannels.Collision);
        using var stream = session.Store.OpenRead(blob.Hash)!;
        var bytes = new u8[blob.Size];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
