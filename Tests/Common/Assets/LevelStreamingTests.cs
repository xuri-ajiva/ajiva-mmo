using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Server.Core.Assets.Cooking;
using Xunit;

namespace Tests.Common.Assets;

/// <summary>Which streamed levels are there around a viewer, and what they are once loaded.</summary>
public sealed class LevelStreamingTests
{
    private static readonly WorldRoot Root = WorldRoot.Of("world", 0);

    private static LevelSubLevel Sub(string level, Vector3 position, f32 load = 50, f32 unload = 60) =>
        new(level, AssetId.FromKey($"{level}/level"), null, 0, position, Quaternion.Identity,
            new Vector3(-10), new Vector3(10), load, unload, [], null, Vector3.One);

    private sealed class Host : IStreamedLevelHost
    {
        public List<string> Log { get; } = [];
        public void Load(StreamedLevel level) => Log.Add($"+{level.Name}");
        public void Unload(StreamedLevel level) => Log.Add($"-{level.Name}");

        public string[] Take()
        {
            string[] log = [.. Log];
            Log.Clear();
            return log;
        }
    }

    [Fact]
    public void A_level_loads_near_its_bounds_and_stays_until_its_unload_distance()
    {
        var host = new Host();
        var streaming = new LevelStreaming(host);
        streaming.SetOuter(StreamedLevel.In([Sub("city", new Vector3(100, 0, 0))], Root));

        streaming.Update(new Vector3(39, 0, 0)); // 51 m to the edge at x = 90
        Assert.Empty(host.Take());
        streaming.Update(new Vector3(41, 0, 0));
        Assert.Equal(["+city"], host.Take());
        streaming.Update(new Vector3(31, 0, 0));
        Assert.Empty(host.Take());
        streaming.Update(new Vector3(29, 0, 0));
        Assert.Equal(["-city"], host.Take());

        streaming.Update(new Vector3(29, 0, 0), reach: 70);
        Assert.Equal(["+city"], host.Take());
    }

    [Fact]
    public void Levels_inside_a_streamed_one_come_after_it_and_go_before_it()
    {
        var host = new Host();
        var streaming = new LevelStreaming(host);
        var city = Assert.Single(StreamedLevel.In([Sub("city", new Vector3(100, 0, 0))], Root));
        streaming.SetOuter([city]);
        streaming.Update(new Vector3(100, 0, 0));
        streaming.SetInner(city, StreamedLevel.In([Sub("house", new Vector3(0, 0, 20)), Sub("city", default)], Root, city));
        streaming.Update(new Vector3(100, 0, 0));
        Assert.Equal(["+city", "+city/house"], host.Take()); // a city in itself would never end
        Assert.Equal(2, streaming.LoadedCount);

        streaming.Update(new Vector3(1000, 0, 0));
        Assert.Equal(["-city/house", "-city"], host.Take());

        // It was read only after it had gone.
        streaming.SetInner(city, StreamedLevel.In([Sub("house", default)], Root, city));
        streaming.Update(new Vector3(100, 0, 0));
        Assert.Equal(["+city"], host.Take());
    }

    [Fact]
    public void A_new_revision_of_the_outer_level_keeps_what_it_still_streams()
    {
        var host = new Host();
        var streaming = new LevelStreaming(host);
        streaming.SetOuter(StreamedLevel.In([Sub("stays", default), Sub("moves", default), Sub("goes", default)], Root));
        streaming.Update(default);
        host.Take();

        streaming.SetOuter(StreamedLevel.In([Sub("stays", default), Sub("moves", new Vector3(1, 0, 0)), Sub("comes", default)], Root));
        Assert.Equal(["-goes", "-moves"], host.Take());
        streaming.Update(default);
        Assert.Equal(["+comes", "+moves"], host.Take().Order());
    }

    [Fact]
    public void A_level_that_is_always_there_loads_however_far_away()
    {
        var host = new Host();
        var streaming = new LevelStreaming(host);
        streaming.SetOuter(StreamedLevel.In([Sub("room", default, LevelSubLevel.AnyDistance, LevelSubLevel.AnyDistance)], Root));
        streaming.Update(new Vector3(1e6f, 0, 0));
        Assert.Equal(["+room"], host.Take());
        streaming.Update(new Vector3(-1e7f, 0, 0));
        Assert.Empty(host.Take());
    }

    [Fact]
    public async Task A_level_has_the_latest_version_of_what_is_always_there()
    {
        using var kit = new LevelCookerTests.ProjectKit();
        kit.CookLevel("room.level.json", Room(0));
        var (house, _) = kit.CookLevel("house.level.json", """
            { "nodes": [
                { "name": "A", "position": [5, 0, 0], "sublevel": { "level": "room.level.json", "embedded": true } },
                { "name": "B", "position": [-5, 0, 0], "sublevel": { "level": "room.level.json", "embedded": true } } ] }
            """);
        var catalog = house.BuildCatalog(null);
        // Far outside of what the house knew of the room when it was cooked, and on one side of the border only.
        Func<Vector3, Vector3, bool> wanted = (_, max) => max.X > 900;
        var before = new CookedSource(house.Store, catalog);
        Assert.Empty((await LevelColliders.LoadAsync(before, WorldRoot.Of("house", 0), wanted, TestContext.Current.CancellationToken)).Colliders);

        var (changed, _) = kit.CookLevel("room.level.json", Room(1000), store: house.Store);
        var after = new CookedSource(house.Store, changed.BuildCatalog(catalog));
        var colliders = await LevelColliders.LoadAsync(after, WorldRoot.Of("house", 0), wanted, TestContext.Current.CancellationToken);
        Assert.Equal([995, 1005], colliders.Colliders.Select(collider => collider.Transform.Position.X).Order());
        Assert.Same(colliders.Colliders[0].Shape, colliders.Colliders[1].Shape);
        var entities = await LevelEntities.LoadAsync(after, WorldRoot.Of("house", 0), token: TestContext.Current.CancellationToken);
        Assert.Equal(["A/Boss", "B/Boss"], entities.Spawns.Select(spawn => spawn.Spawn.Name).Order());
        Assert.All(entities.Spawns, spawn => Assert.InRange(spawn.Spawn.Position.X, 990, 1010));

        static string Room(i32 x) => $$"""
            {
              "assets": { "box": "../Props/box.obj", "boss": "../Props/boss.prefab.json" },
              "nodes": [
                { "name": "Floor", "position": [{{x}}, 0, 0], "mesh": "@box#mesh/Box", "material": "@box#material/Red" },
                { "name": "Boss", "position": [{{x}}, 0, 0], "prefab": "@boss" }
              ]
            }
            """;
    }

    [Fact]
    public async Task What_a_level_spawns_follows_a_prefab_deep_inside_it()
    {
        using var kit = new LevelCookerTests.ProjectKit();
        var captain = Path.Combine(kit.PropsDir, "captain.prefab.json");
        void WriteCaptain(i32 health) => File.WriteAllText(captain,
            $$"""{ "entities": [ { "components": { "Health": { "Current": {{health}}, "Max": 9 } } } ] }""");
        WriteCaptain(1);
        File.WriteAllText(Path.Combine(kit.PropsDir, "guard.prefab.json"), """{ "entities": [ {}, { "parent": 0, "prefab": "captain.prefab.json" } ] }""");
        File.WriteAllText(Path.Combine(kit.LevelsDir, "room.level.json"), """{ "nodes": [ { "name": "Guard", "prefab": "../Props/guard.prefab.json" } ] }""");
        var (house, _) = kit.CookLevel("house.level.json", """{ "nodes": [ { "name": "A", "sublevel": { "level": "room.level.json", "embedded": true } } ] }""");
        var catalog = house.BuildCatalog(null);
        var before = await LoadAsync(catalog);

        WriteCaptain(2);
        var changed = new CookSession(house.Store);
        var id = new PrefabCooker(changed, new Dictionary<AssetId, AssetType>()).Cook(captain, "captain");
        var after = await LoadAsync(changed.BuildCatalog(catalog));

        Assert.Contains(id, before.Assets);
        Assert.False(before.Content.SetEquals(after.Content));
        Assert.Equal((1, 2), (HealthOf(before), HealthOf(after)));

        Task<LevelEntities> LoadAsync(AssetCatalog revision) =>
            LevelEntities.LoadAsync(new CookedSource(house.Store, revision), WorldRoot.Of("house", 0), token: TestContext.Current.CancellationToken);

        static i32 HealthOf(LevelEntities entities) => ComponentTypes.Get<Health>().Read(Assert.Single(entities.Spawns).Prefab.Entities
            .SelectMany(entity => entity.Components).Single(component => component.Type == Health.ComponentTypeId).Data).Current;
    }

    /// <summary>The same rooms, once written into the level and once levels of their own, turned, scaled and inside each other.</summary>
    [Fact]
    public async Task A_streamed_level_has_what_it_would_have_if_its_nodes_were_in_the_outer_one()
    {
        using var kit = new LevelCookerTests.ProjectKit();
        File.WriteAllText(Path.Combine(kit.LevelsDir, "closet.level.json"), Level(Closet("")));
        File.WriteAllText(Path.Combine(kit.LevelsDir, "room.level.json"),
            Level(Room("", """ "sublevel": { "level": "closet.level.json", "embedded": true } """)));
        const string room = """ "sublevel": { "level": "room.level.json" } """;
        var streamed = await LoadAsync(room, room);
        var written = await LoadAsync(Written("A/"), Written("B/"));

        Assert.Equal(4, written.Colliders.Colliders.Count);
        Assert.Equal(4, streamed.Colliders.Colliders.Count);
        foreach (var (want, got) in written.Colliders.Colliders.OrderBy(Order).Zip(streamed.Colliders.Colliders.OrderBy(Order)))
        {
            Near(want.Transform.Position, got.Transform.Position);
            Near(Vector3.Transform(new Vector3(1, 2, 3), want.Transform.Rotation), Vector3.Transform(new Vector3(1, 2, 3), got.Transform.Rotation));
            Assert.Equal(want.Material, got.Material);
        }

        foreach (var (want, got) in written.Colliders.Triggers.OrderBy(t => t.Name).Zip(streamed.Colliders.Triggers.OrderBy(t => t.Name)))
        {
            Assert.Equal((want.Name, want.Size), (got.Name, got.Size));
            Near(want.Position, got.Position);
            Near(want.Effects!.Wind!.Value, got.Effects!.Wind!.Value);
        }

        Assert.Equal(2, written.Colliders.Volumes.Count);
        Assert.Equal(2, streamed.Colliders.Volumes.Count);
        Assert.Equal(2, written.Entities.Spawns.Count);
        foreach (var (want, got) in written.Entities.Spawns.OrderBy(s => s.Spawn.Name).Zip(streamed.Entities.Spawns.OrderBy(s => s.Spawn.Name)))
        {
            Assert.Equal((want.Spawn.Name, want.Spawn.Scale), (got.Spawn.Name, got.Spawn.Scale));
            Near(want.Spawn.Position, got.Spawn.Position);
        }

        async Task<(LevelColliderSet Colliders, LevelEntities Entities)> LoadAsync(string a, string b)
        {
            var (session, _) = kit.CookLevel("house.level.json", Level($$"""
                { "name": "A", "position": [5, 0, 0], {{a}} },
                { "name": "B", "position": [-5, 1, 2], "rotation": [90, 0, 0], "scale": [2, 2, 2], {{b}} }
                """));
            var source = new CookedSource(session);
            return (await LevelColliders.LoadAsync(source, WorldRoot.Of("house", 0), token: TestContext.Current.CancellationToken),
                await LevelEntities.LoadAsync(source, WorldRoot.Of("house", 0), token: TestContext.Current.CancellationToken));
        }

        static string Level(string nodes) => $$"""
            {
              "assets": { "box": "../Props/box.obj", "boss": "../Props/boss.prefab.json" },
              "physicsMaterials": { "ice": { "friction": 0.01 } },
              "nodes": [ {{nodes}} ]
            }
            """;

        static string Written(string prefix) =>
            $$""" "children": [ {{Room(prefix, $$""" "children": [ {{Closet($"{prefix}Closet/")}} ] """)}} ] """;

        static string Room(string prefix, string closet) => $$"""
            { "name": "{{prefix}}Floor", "rotation": [0, 90, 0], "mesh": "@box#mesh/Box", "material": "@box#material/Red", "physics": { "material": "ice" } },
            { "name": "{{prefix}}Draft", "position": [0, 2, 0], "trigger": { "size": [2, 3, 4], "wind": [3, 0, 0] } },
            { "name": "{{prefix}}Closet", "position": [0, 0, 6], "rotation": [180, 0, 0], {{closet}} }
            """;

        static string Closet(string prefix) => $$"""
            { "name": "{{prefix}}Shelf", "position": [0, 1, 0], "mesh": "@box#mesh/Box", "material": "@box#material/Red" },
            { "name": "{{prefix}}Boss", "position": [1, 0, 0], "rotation": [30, 0, 0], "prefab": "@boss" }
            """;

        static f32 Order(StaticCollider collider) => collider.Transform.Position.X * 100 + collider.Transform.Position.Z;
        static void Near(Vector3 want, Vector3 got) => Assert.True(Vector3.Distance(want, got) < 1e-3f, $"{got} instead of {want}");
    }

    [Fact]
    public async Task Whoever_keeps_an_area_gets_the_streamed_levels_in_it_and_the_level_without_a_broken_one()
    {
        using var kit = new LevelCookerTests.ProjectKit();
        File.WriteAllText(Path.Combine(kit.LevelsDir, "house.level.json"), """
            {
              "assets": { "box": "../Props/box.obj", "boss": "../Props/boss.prefab.json" },
              "nodes": [
                { "name": "Wall", "scale": [4, 4, 1], "mesh": "@box#mesh/Box", "material": "@box#material/Red" },
                { "name": "Boss", "prefab": "@boss" }
              ]
            }
            """);
        var (session, _) = kit.CookLevel("world.level.json", """
            {
              "nodes": [
                { "name": "Near", "position": [10, 0, 0], "sublevel": { "level": "house.level.json" } },
                { "name": "Far", "position": [500, 0, 0], "sublevel": { "level": "house.level.json" } },
                { "name": "Lost", "position": [20, 0, 0], "sublevel": { "level": "lost/level" } }
              ]
            }
            """);
        var source = new CookedSource(session);
        var token = TestContext.Current.CancellationToken;

        var colliders = await LevelColliders.LoadAsync(source, WorldRoot.Of("world", 0), (min, _) => min.X < 100, token);
        Assert.Equal(new Vector3(10, 0, 0), Assert.Single(colliders.Colliders).Transform.Position);
        Assert.StartsWith("Lost: ", Assert.Single(colliders.Problems));
        // It loads again once the missing one is published.
        Assert.Contains(AssetId.FromKey("lost/level"), colliders.ClosureAssets);
        Assert.Contains(AssetId.FromKey("house/level"), colliders.ClosureAssets);

        var entities = await LevelEntities.LoadAsync(source, WorldRoot.Of("world", 0), (min, _) => min.X < 100, token);
        Assert.Equal("Near/Boss", Assert.Single(entities.Spawns).Spawn.Name);
        Assert.StartsWith("Lost: ", Assert.Single(entities.Problems));
        Assert.Contains(AssetId.FromKey("lost/level"), entities.Assets);

        // The cook measured the house; nothing told how large the lost one is.
        Assert.Equal((new Vector3(0, 0, 0), new Vector3(4, 4, 0)), (colliders.Streamed[0].BoundsMin, colliders.Streamed[0].BoundsMax));
        Assert.Equal(LevelCooker.DefaultSubLevelMax, colliders.Streamed[2].BoundsMax);
    }
}
