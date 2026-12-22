using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Common.Assets;
using Common.Ecs;
using Common.Physics;
using MemoryPack;
using Microsoft.Extensions.Logging.Abstractions;
using Server.Common.Assets.Cooking;
using Xunit;

namespace Common.Tests.Assets;

public sealed class LevelCookerTests
{
    private static readonly VertexLayout Layout = new(60,
    [
        new("Position", VertexElementFormat.Float32x3, 0),
        new("Tex0Coord", VertexElementFormat.Float32x2, 12),
        new("Tex1Coord", VertexElementFormat.Float32x2, 20),
        new("Normal", VertexElementFormat.Float32x3, 28),
        new("Tangent", VertexElementFormat.Float32x4, 44),
    ]);

    internal sealed class ProjectKit : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ajiva-level-" + Guid.NewGuid().ToString("N"));
        public string ProjectRoot { get; }
        public string LevelsDir { get; }
        public string PropsDir { get; }

        public ProjectKit()
        {
            ProjectRoot = Path.Combine(_root, "GameData");
            LevelsDir = Path.Combine(ProjectRoot, "Levels");
            PropsDir = Path.Combine(ProjectRoot, "Props");
            Directory.CreateDirectory(LevelsDir);
            Directory.CreateDirectory(PropsDir);

            File.WriteAllText(Path.Combine(ProjectRoot, AssetProject.FileName), """
                {
                  "name": "test-mmo",
                  "tags": {
                    "indoor": "Inside a room",
                    "destructible": "Can break",
                    "boss_room": "Boss encounter area",
                    "lantern": "Lantern light",
                    "procedural_room": "Generated annex"
                  }
                }
                """);

            File.WriteAllText(Path.Combine(PropsDir, "box.obj"), """
                mtllib box.mtl
                o Box
                v 0 0 0
                v 1 0 0
                v 1 1 0
                v 0 1 0
                vn 0 0 1
                usemtl Red
                f 1//1 2//1 3//1 4//1
                """);
            File.WriteAllLines(Path.Combine(PropsDir, "box.mtl"), ["newmtl Red", "Kd 1 0 0"]);

            File.WriteAllText(Path.Combine(PropsDir, "crate.prefab.json"), """
                {
                  "entities": [
                    {
                      "components": {
                        "Renderable": { "Mesh": "box.obj#mesh/Box", "Material": "box.obj#material/Red" }
                      }
                    },
                    {
                      "parent": 0,
                      "components": {
                        "Position": { "Value": [0, 1, 0] },
                        "Renderable": { "Mesh": "box.obj#mesh/Box", "Material": "box.obj#material/Red" }
                      }
                    }
                  ]
                }
                """);

            File.WriteAllText(Path.Combine(PropsDir, "boss.prefab.json"), """
                {
                  "entities": [
                    {
                      "components": {
                        "Health": { "Current": 500, "Max": 500 },
                        "Renderable": { "Mesh": "box.obj#mesh/Box", "Material": "box.obj#material/Red" }
                      }
                    }
                  ]
                }
                """);
        }

        public (CookSession Session, AssetId Id) CookLevel(string levelFileName, string json, bool allowNewTags = false)
        {
            var levelPath = Path.Combine(LevelsDir, levelFileName);
            File.WriteAllText(levelPath, json);
            var project = AssetProject.FindUpwards(LevelsDir, ProjectRoot);
            Assert.NotNull(project);
            var session = new CookSession(new MemoryBlobStore());
            var models = new ModelSources(session, new SourceFiles(ProjectRoot), null, new ModelCookOptions("", Layout),
                NullLogger.Instance);
            var cooker = new LevelCooker(session, new Dictionary<AssetId, AssetType>(), models, project.Tags,
                allowNewTags, NullLogger.Instance);
            var key = Path.GetFileName(levelPath)[..^LevelCooker.LevelSuffix.Length].ToLowerInvariant();
            var id = cooker.Cook(levelPath, key);
            return (session, id);
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }

    private static T ReadBlob<T>(CookSession session, AssetEntry entry, AssetChannels channel)
    {
        var blob = entry.Blobs.Single(b => (b.Channel & channel) != 0);
        using var stream = session.Store.OpenRead(blob.Hash)!;
        var bytes = new u8[blob.Size];
        stream.ReadExactly(bytes);
        return MemoryPackSerializer.Deserialize<T>(bytes)!;
    }

    [Fact]
    public void Project_manifest_loads_name_and_tags_from_ancestor_folder()
    {
        using var kit = new ProjectKit();
        var project = AssetProject.FindUpwards(kit.LevelsDir);

        Assert.NotNull(project);
        Assert.Equal("test-mmo", project.Name);
        Assert.True(project.Tags.Contains("indoor"));
        Assert.True(project.Tags.Contains("BOSS_ROOM"));
        Assert.False(project.Tags.Contains("nonexistent"));
    }

    [Fact]
    public void Level_cooks_three_channel_blobs_hierarchy_lights_probes_zones_physics_scripts_and_preload()
    {
        using var kit = new ProjectKit();
        var (session, levelId) = kit.CookLevel("dungeon.level.json", """
            // Full level test
            {
              "assets": {
                "box":   "../Props/box.obj",
                "crate": "../Props/crate.prefab.json"
              },
              "preload": {
                "boss": "../Props/boss.prefab.json"
              },
              "physicsMaterials": {
                "stone": { "density": 2400, "friction": 0.7, "restitution": 0.1, "bondStrength": 500 }
              },
              "environment": {
                "sun": { "timeOfDay": 17.2, "sunriseHeading": 45 },
                "fog": { "enabled": true, "density": 0.04, "color": [0.9, 0.8, 1.0] },
                "colorGrading": { "exposure": 1.3, "toneMapper": "AgX" }
              },
              "nodes": [
                {
                  "name": "Room",
                  "position": [10, 0, 0],
                  "rotation": [90, 0, 0],
                  "children": [
                    {
                      "name": "Wall",
                      "position": [0, 0, 2],
                      "mesh": "@box#mesh/Box",
                      "material": "@box#material/Red",
                      "channels": "solid",
                      "tags": ["indoor"],
                      "physics": { "body": "destructible", "material": "stone", "anchor": true }
                    },
                    {
                      "name": "StaticCrates",
                      "position": [1, 0, 0],
                      "prefab": "@crate",
                      "channels": "solid",
                      "tags": ["indoor"]
                    },
                    {
                      "name": "DynamicCrates",
                      "position": [2, 0, 0],
                      "prefab": "@crate",
                      "channels": "actor",
                      "tags": ["destructible"],
                      "overrides": { "Health": { "Current": 30, "Max": 30 } }
                    },
                    {
                      "name": "Lantern",
                      "position": [0, 3, 0],
                      "light": {
                        "type": "point",
                        "color": [1.0, 0.6, 0.2],
                        "intensity": 8.0,
                        "radius": 14.0,
                        "castShadows": false,
                        "motion": { "kind": "flicker", "speed": 5.0, "intensityAmplitude": 0.1 }
                      },
                      "tags": ["lantern"]
                    },
                    {
                      "name": "RoomProbe",
                      "probe": { "size": [12, 6, 12], "blendDistance": 1.5, "priority": 2 },
                      "tags": ["indoor"]
                    },
                    {
                      "name": "FogZone",
                      "zone": { "size": [10, 5, 10], "blendDistance": 2.0, "priority": 1, "fog": { "density": 0.08 } },
                      "tags": ["indoor"]
                    },
                    {
                      "name": "ArenaTrigger",
                      "trigger": { "size": [8, 4, 8], "gravity": [0, 0, 5], "wind": [1, 0, 0], "delete": true, "priority": 2 },
                      "tags": ["boss_room"]
                    },
                    {
                      "name": "BossSpawn",
                      "position": [0, 0, -4],
                      "marker": "boss_spawn",
                      "tags": ["boss_room"]
                    },
                    {
                      "name": "Encounter",
                      "script": {
                        "type": "BossEncounter",
                        "slots": {
                          "BossPrefab": "@boss",
                          "Spawn": "#BossSpawn",
                          "WaveCount": 2
                        }
                      },
                      "tags": ["boss_room"]
                    }
                  ]
                }
              ]
            }
            """);

        Assert.Equal(AssetId.FromKey("dungeon/level"), levelId);
        var entry = session.Entries.Single(e => e.Id == levelId);
        Assert.Equal(AssetType.Level, entry.Type);
        Assert.Equal(3, entry.Blobs.Count);

        var render = ReadBlob<LevelRenderData>(session, entry, AssetChannels.Render);
        var collision = ReadBlob<LevelCollisionData>(session, entry, AssetChannels.Collision);
        var logic = ReadBlob<LevelLogicData>(session, entry, AssetChannels.Logic);

        // 1 wall + 2 baked entities from StaticCrates = 3 static render instances, 3 colliders
        Assert.Equal(3, render.Geometry.Instances.Count);
        Assert.Equal(3, collision.Instances.Count);

        // Check nested transform: parent at (10,0,0) rotated +90 deg around Y maps local (0,0,2) -> (12, 0, 0).
        var wallPos = render.Geometry.Instances[0].Transform.Translation;
        Assert.True(Vector3.Distance(new Vector3(12, 0, 0), wallPos) < 1e-4f, $"Got {wallPos}");

        // Physics material & destructible anchor preserved on wall collider
        Assert.Single(collision.Materials);
        Assert.Equal("stone", collision.Materials[0].Name);
        Assert.Equal(PhysicsBodyKind.Destructible, collision.Instances[0].BodyKind);
        Assert.Equal(0, collision.Instances[0].MaterialIndex);
        Assert.True(collision.Instances[0].Anchor);
        var trigger = Assert.Single(collision.Triggers);

        // What the trigger does turns with its node (+90 deg around Y), and becomes a volume of the physics.
        var volume = Assert.Single(LevelColliders.Build(collision, _ => null).Volumes);
        Assert.True(Vector3.Distance(new Vector3(5, 0, 0), volume.Gravity!.Value) < 1e-4f, $"Got {volume.Gravity}");
        Assert.True(Vector3.Distance(new Vector3(0, 0, -1), volume.Wind) < 1e-4f, $"Got {volume.Wind}");
        Assert.Equal((trigger.Position, new Vector3(4, 2, 4), true, 2), (volume.Transform.Position, volume.HalfExtents, volume.Discards, volume.Priority));
        Assert.True(volume.Drag > 0, "wind without drag would do nothing");

        // Environment, light, probe, zone
        Assert.NotNull(render.Environment);
        Assert.Equal(17.2f, render.Environment.Sun?.TimeOfDay);
        Assert.Equal(LevelToneMapper.AgX, render.Environment.ColorGrading?.ToneMapper);
        var light = Assert.Single(render.Lights);
        Assert.Equal("Lantern", light.Name);
        Assert.False(light.CastShadows);
        Assert.Equal(LevelLightMotionKind.Flicker, light.Motion?.Kind);
        Assert.Single(render.Probes);
        Assert.Single(render.Zones);

        // Dynamic spawn, marker, script slots, preload
        var spawn = Assert.Single(logic.Spawns);
        Assert.Equal("DynamicCrates", spawn.Name);
        Assert.Equal(AssetId.FromKey("crate/prefab"), spawn.Prefab);
        Assert.Single(spawn.Components);
        var marker = Assert.Single(logic.Markers);
        Assert.Equal("boss_spawn", marker.Role);
        var script = Assert.Single(logic.Scripts);
        Assert.Equal("BossEncounter", script.ScriptType);
        Assert.Equal(AssetId.FromKey("boss/prefab"), script.Slots["BossPrefab"].Asset);
        Assert.Equal("BossSpawn", script.Slots["Spawn"].Text);
        Assert.Equal(LevelSlotKind.Node, script.Slots["Spawn"].Kind);
        Assert.Equal(2.0, script.Slots["WaveCount"].Number);
        Assert.Equal(AssetId.FromKey("boss/prefab"), logic.Preload["boss"]);

        // Channel-filtered catalog closures work out of the box for client Render vs server Collision|Logic!
        var catalog = session.BuildCatalog(null);
        var clientClosure = catalog.ResolveClosure(levelId, AssetChannels.Render);
        Assert.Contains(clientClosure.Assets, a => a.Id == AssetId.FromKey("boss/prefab"));
        Assert.Contains(clientClosure.Assets, a => a.Type == AssetType.Mesh);
        Assert.Contains(clientClosure.Assets, a => a.Type == AssetType.Material);

        var serverClosure = catalog.ResolveClosure(levelId, AssetChannels.Collision | AssetChannels.Logic);
        Assert.Contains(serverClosure.Assets, a => a.Id == AssetId.FromKey("boss/prefab"));
        Assert.Contains(serverClosure.Assets, a => a.Type == AssetType.Mesh);
        Assert.DoesNotContain(serverClosure.Assets, a => a.Type == AssetType.Material);
    }

    [Fact]
    public void Streamed_and_procedural_sublevels_stay_soft_references_outside_parent_closure()
    {
        using var kit = new ProjectKit();
        File.WriteAllText(Path.Combine(kit.LevelsDir, "city.level.json"), """
            {
              "assets": { "box": "../Props/box.obj" },
              "nodes": [
                { "name": "Tower", "mesh": "@box#mesh/Box", "material": "@box#material/Red" }
              ]
            }
            """);

        var (session, worldId) = kit.CookLevel("world.level.json", """
            {
              "assets": { "city": "city.level.json" },
              "nodes": [
                {
                  "name": "CapitalCity",
                  "position": [500, 0, 0],
                  "sublevel": {
                    "level": "@city",
                    "loadDistance": 300,
                    "unloadDistance": 360
                  }
                },
                {
                  "name": "ProcRoom",
                  "position": [0, 0, -40],
                  "sublevel": {
                    "generator": "crypt_v1",
                    "seed": 99,
                    "loadDistance": 40
                  },
                  "tags": ["procedural_room"]
                }
              ]
            }
            """);

        var catalog = session.BuildCatalog(null);
        var closure = catalog.ResolveClosure(worldId, AssetChannels.All);
        // Streamed sub-level MUST NOT be pulled into the parent world's catalog closure.
        Assert.DoesNotContain(closure.Assets, a => a.Id == AssetId.FromKey("city/level"));

        var worldEntry = session.Entries.Single(e => e.Id == worldId);
        var render = ReadBlob<LevelRenderData>(session, worldEntry, AssetChannels.Render);
        Assert.Equal(2, render.SubLevels.Count);
        Assert.Equal(AssetId.FromKey("city/level"), render.SubLevels[0].Level);
        Assert.Equal("crypt_v1", render.SubLevels[1].Generator);
        Assert.Equal(99UL, render.SubLevels[1].Seed);
    }

    [Fact]
    public void Embedded_sublevel_flattens_into_parent_with_world_transform()
    {
        using var kit = new ProjectKit();
        File.WriteAllText(Path.Combine(kit.LevelsDir, "room.level.json"), """
            {
              "assets": { "box": "../Props/box.obj" },
              "nodes": [
                { "name": "Floor", "position": [0, 0, 0], "mesh": "@box#mesh/Box", "material": "@box#material/Red" },
                { "name": "Torch", "position": [0, 2, 0], "light": { "color": [1, 0.5, 0], "intensity": 5, "radius": 8 } }
              ]
            }
            """);

        var (session, parentId) = kit.CookLevel("house.level.json", """
            {
              "assets": { "room": "room.level.json" },
              "nodes": [
                { "name": "EastWing", "position": [20, 0, 5], "sublevel": { "level": "@room", "embedded": true } }
              ]
            }
            """);

        var parentEntry = session.Entries.Single(e => e.Id == parentId);
        var render = ReadBlob<LevelRenderData>(session, parentEntry, AssetChannels.Render);
        Assert.Empty(render.SubLevels);
        var floor = Assert.Single(render.Geometry.Instances);
        Assert.Equal(new Vector3(20, 0, 5), floor.Transform.Translation);
        var light = Assert.Single(render.Lights);
        Assert.Equal(new Vector3(20, 2, 5), light.Position);
    }

    [Fact]
    public void Embedded_levels_bring_all_they_have_and_their_own_names()
    {
        using var kit = new ProjectKit();
        File.WriteAllText(Path.Combine(kit.LevelsDir, "closet.level.json"), """
            { "nodes": [ { "name": "Hook", "marker": "hook", "position": [0, 1, 0] } ] }
            """);
        File.WriteAllText(Path.Combine(kit.LevelsDir, "room.level.json"), """
            {
              "assets": { "thing": "../Props/box.obj", "closet": "closet.level.json" },
              "preload": { "extra": "@thing#material/Red" },
              "physicsMaterials": { "floor": { "friction": 0.9 } },
              "environment": { "sun": { "timeOfDay": 3 } },
              "nodes": [
                { "name": "Floor", "mesh": "@thing#mesh/Box", "material": "@thing#material/Red", "physics": { "material": "floor" } },
                { "name": "Mood", "zone": { "size": [4, 4, 4], "fog": { "density": 0.5 } } },
                { "name": "Door", "trigger": { "size": [1, 2, 1] }, "script": { "type": "Door", "slots": { "opens": "#Floor" } } },
                { "name": "Closet", "position": [0, 0, 3], "sublevel": { "level": "@closet", "embedded": true } },
                { "name": "Garden", "position": [0, 0, 9], "sublevel": { "level": "garden/level" } }
              ]
            }
            """);

        var (session, id) = kit.CookLevel("house.level.json", """
            {
              "assets": { "room": "room.level.json" },
              "physicsMaterials": { "floor": { "friction": 0.1 } },
              "environment": { "sun": { "timeOfDay": 15 } },
              "nodes": [
                { "name": "A", "sublevel": { "level": "@room", "embedded": true } },
                { "name": "B", "position": [10, 0, 0], "rotation": [180, 0, 0], "scale": [2, 2, 2], "sublevel": { "level": "@room", "embedded": true } }
              ]
            }
            """);

        var entry = session.Entries.Single(e => e.Id == id);
        var render = ReadBlob<LevelRenderData>(session, entry, AssetChannels.Render);
        var collision = ReadBlob<LevelCollisionData>(session, entry, AssetChannels.Collision);
        var logic = ReadBlob<LevelLogicData>(session, entry, AssetChannels.Logic);

        Assert.Equal(15, render.Environment!.Sun!.TimeOfDay);
        Assert.Equal(["A/Mood", "B/Mood"], render.Zones.Select(zone => zone.Name));
        Assert.Equal([new Vector3(4), new Vector3(8)], render.Zones.Select(zone => zone.Size));
        Assert.Equal(["A/Door", "B/Door"], collision.Triggers.Select(trigger => trigger.Name));
        Assert.Equal(["A/Floor", "B/Floor"], logic.Scripts.Select(script => script.Slots["opens"].Text));
        Assert.Equal(["A/extra", "B/extra"], logic.Preload.Keys.Order());
        Assert.All(collision.Instances, floor => Assert.Equal(0.9f, collision.Materials[floor.MaterialIndex].Friction));
        Assert.Equal(["A/Closet/Hook", "B/Closet/Hook"], logic.Markers.Select(marker => marker.Name));
        Assert.True(Vector3.Distance(new Vector3(10, 2, -6), logic.Markers[1].Position) < 1e-4f);
        var garden = render.SubLevels[1];
        Assert.Equal(("B/Garden", new Vector3(2)), (garden.Name, garden.Scale));
        Assert.True(Vector3.Distance(new Vector3(10, 0, -18), garden.Position) < 1e-4f);
        // Only what is asked for becomes an asset: an embedded level is part of its parent.
        Assert.DoesNotContain(session.Entries, e => e.Id == AssetId.FromKey("room/level"));
    }

    [Fact]
    public void A_level_that_contains_itself_does_not_cook()
    {
        using var kit = new ProjectKit();
        File.WriteAllText(Path.Combine(kit.LevelsDir, "a.level.json"),
            """{ "nodes": [ { "sublevel": { "level": "b.level.json", "embedded": true } } ] }""");
        var error = Assert.Throws<InvalidDataException>(() => kit.CookLevel("b.level.json",
            """{ "nodes": [ { "sublevel": { "level": "a.level.json" } } ] }"""));
        Assert.Contains("cyclic", error.Message);
    }

    [Fact]
    public void Unknown_tags_fail_by_default_and_succeed_when_allowNewTags_is_set()
    {
        using var kit = new ProjectKit();
        const string levelJson = """
            {
              "nodes": [
                { "name": "Secret", "marker": "secret", "tags": ["unregistered_tag"] }
              ]
            }
            """;

        var error = Assert.Throws<InvalidDataException>(() => kit.CookLevel("bad-tag.level.json", levelJson));
        Assert.Contains("unregistered_tag", error.Message);

        var (_, okId) = kit.CookLevel("allowed-tag.level.json", levelJson, allowNewTags: true);
        Assert.Equal(AssetId.FromKey("allowed-tag/level"), okId);
    }

    [Fact]
    public void What_editors_read_of_a_node_is_what_a_cook_makes_of_it()
    {
        const string node = """
            {
              "name": "Shrine", "position": [1, 2, 3], "rotation": [90, 0, 0], "scale": [2, 1, 1],
              "light": { "color": [1, 0.5, 0.2], "motion": { "kind": "orbit", "radius": 2 } },
              "probe": { "size": [4, 5, 6] },
              "zone": { "size": [7, 8, 9], "fog": { "density": 0.1 } },
              "trigger": { "wind": [1, 0, 0] }
            }
            """;
        const string environment = """{ "sun": { "timeOfDay": 7 }, "sky": { "cubemap": "sky/texture" } }""";
        using var kit = new ProjectKit();
        var (session, id) = kit.CookLevel("shrine.level.json",
            $$"""{ "environment": { "sun": { "timeOfDay": 7 } }, "nodes": [ {{node}} ] }""");
        var entry = session.Entries.Single(e => e.Id == id);
        var render = ReadBlob<LevelRenderData>(session, entry, AssetChannels.Render);
        var collision = ReadBlob<LevelCollisionData>(session, entry, AssetChannels.Collision);

        var features = LevelCooker.ReadFeatures(JsonNode.Parse(node)!.AsObject(), new Vector3(1, 2, 3),
            Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(MathF.PI / 2, 0, 0)), new Vector3(2, 1, 1), AssetId.FromKey);

        Assert.Equal(Assert.Single(render.Lights), features.Light);
        Assert.Equal(Assert.Single(render.Probes), features.Probe);
        Assert.Equal(Assert.Single(render.Zones), features.Zone);
        Assert.Equal(Assert.Single(collision.Triggers), features.Trigger);
        var read = LevelCooker.ReadEnvironment(JsonNode.Parse(environment)!.AsObject(), AssetId.FromKey);
        Assert.Equal(render.Environment!.Sun, read.Sun);
        Assert.Equal(AssetId.FromKey("sky/texture"), read.Sky?.Cubemap);
        Assert.Throws<InvalidDataException>(() => LevelCooker.ReadEnvironment(JsonNode.Parse("""{ "sum": {} }""")!.AsObject(), AssetId.FromKey));
    }

    [Fact]
    public void Explicit_channel_arrays_and_invalid_channel_presets_are_handled()
    {
        using var kit = new ProjectKit();
        var (session, id) = kit.CookLevel("custom-channels.level.json", """
            {
              "assets": { "box": "../Props/box.obj" },
              "nodes": [
                {
                  "name": "GhostMesh",
                  "mesh": "@box#mesh/Box",
                  "material": "@box#material/Red",
                  "channels": ["render"]
                }
              ]
            }
            """);

        var entry = session.Entries.Single(e => e.Id == id);
        var render = ReadBlob<LevelRenderData>(session, entry, AssetChannels.Render);
        var collision = ReadBlob<LevelCollisionData>(session, entry, AssetChannels.Collision);
        Assert.Single(render.Geometry.Instances);
        Assert.Empty(collision.Instances);

        var bad = Assert.Throws<InvalidDataException>(() => kit.CookLevel("bad-channel.level.json", """
            { "nodes": [ { "name": "Bad", "channels": "renderCollision" } ] }
            """));
        Assert.Contains("renderCollision", bad.Message);
    }

    [Fact]
    public void A_node_can_turn_off_the_shadows_of_what_it_draws()
    {
        using var kit = new ProjectKit();
        var (session, id) = kit.CookLevel("lamps.level.json", """
            {
              "nodes": [
                { "name": "Wall", "mesh": "../Props/box.obj#mesh/Box", "material": "../Props/box.obj#material/Red" },
                { "name": "Shade", "mesh": "../Props/box.obj#mesh/Box", "material": "../Props/box.obj#material/Red", "castShadows": false },
                { "name": "Baked", "prefab": "../Props/crate.prefab.json", "channels": "visual", "castShadows": false },
                { "name": "Spawned", "prefab": "../Props/crate.prefab.json", "castShadows": false }
              ]
            }
            """);

        var level = session.Entries.Single(entry => entry.Id == id);
        var instances = ReadBlob<LevelRenderData>(session, level, AssetChannels.Render).Geometry.Instances;
        Assert.Equal([ShadowCasting.On, ShadowCasting.Off, ShadowCasting.Off, ShadowCasting.Off], instances.Select(part => part.Shadows));
        Assert.False(Assert.Single(ReadBlob<LevelLogicData>(session, level, AssetChannels.Logic).Spawns).CastShadows);
    }

    [Fact]
    public void Dynamic_parts_of_a_model_are_spawned_at_rest_instead_of_being_level_geometry()
    {
        using var kit = new ProjectKit();
        File.WriteAllText(Path.Combine(kit.PropsDir, "hall.obj"), """
            o Wall
            v 0 0 0
            v 4 0 0
            v 4 4 0
            f 1 2 3
            o Crate
            v -1 -1 -1
            v 1 1 -1
            v 1 1 1
            v -1 -1 1
            f 4 5 6 7
            """);
        var (session, id) = kit.CookLevel("hall.level.json", """
            {
              "nodes": [
                {
                  "name": "Hall", "position": [5, 0, 0], "scale": [2, 2, 2], "model": "../Props/hall.obj",
                  "physics": { "body": "static", "dynamicMeshes": { "Crate": "wood" } }
                }
              ]
            }
            """);

        var level = session.Entries.Single(entry => entry.Id == id);
        var wall = Assert.Single(ReadBlob<LevelRenderData>(session, level, AssetChannels.Render).Geometry.Instances).Mesh;
        Assert.Equal(wall, Assert.Single(ReadBlob<LevelCollisionData>(session, level, AssetChannels.Collision).Instances).Mesh);

        var crate = Assert.Single(ReadBlob<LevelLogicData>(session, level, AssetChannels.Logic).Spawns);
        var world = new EcsWorld(EcsSide.Server);
        var entity = Assert.Single(PrefabSpawner.Spawn(world, new PrefabData([new PrefabEntity(-1, crate.Components)]),
            crate.Position, crate.Rotation, scale: crate.Scale));
        Assert.Equal((new Vector3(5, 0, 0), new Vector3(2)), (crate.Position, crate.Scale));
        var body = world.Store<RigidBody>().Get(entity);
        Assert.Equal((BodyType.Dynamic, Vector3.One, SurfaceMaterial.Wood), (body.Type, body.Size, body.Material));
        Assert.True(world.Store<Velocity>().Get(entity).Resting);
    }

    [Theory]
    [InlineData("""{ "dynamicMeshes": { "Crat": "wood" } }""", "no mesh 'Crat'")]
    [InlineData("""{ "body": "dynamic" }""", "origin in its middle")]
    public void A_part_that_cannot_be_dynamic_is_named(string physics, string expected)
    {
        using var kit = new ProjectKit();
        var error = Assert.Throws<InvalidDataException>(() => kit.CookLevel("hall.level.json",
            $$"""{ "nodes": [ { "name": "Hall", "model": "../Props/box.obj", "physics": {{physics}} } ] }"""));
        Assert.Contains(expected, error.Message);
    }
}
