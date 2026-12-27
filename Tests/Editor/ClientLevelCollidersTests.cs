using System.Diagnostics;
using System.Numerics;
using Engine.Client.Core.Game;
using Engine.Common.Core.Assets;
using MemoryPack;
using Microsoft.Extensions.Logging.Abstractions;
using Engine.Server.Core.Assets.Cooking;
using Xunit;

namespace Tests.Editor;

/// <summary>A client walking past a level that is streamed into the one it is in, while someone republishes it.</summary>
public sealed class ClientLevelCollidersTests
{
    [Fact]
    public async Task Collision_of_streamed_levels_comes_goes_and_follows_the_catalog()
    {
        var source = new Source();
        source.Publish(("world", Level("Ground", new LevelSubLevel("City", AssetId.FromKey("city/level"), null, 0, new Vector3(200, 0, 0),
            Quaternion.Identity, new Vector3(-10), new Vector3(10), 50, 60, [], null, Vector3.One))), ("city", Level("Gate")));
        using var level = new ClientLevelColliders(source, NullLogger.Instance);
        level.SetLevel("world");

        Assert.Equal(["Ground"], await NextAsync(default));
        Assert.Equal(["Ground", "City/Gate"], await NextAsync(new Vector3(180, 0, 0)));

        source.Publish(("city", Level("Tower")));
        Assert.Equal(["Ground", "City/Tower"], await NextAsync(new Vector3(180, 0, 0)));
        Assert.Null(level.Update(new Vector3(180, 0, 0), 0));

        Assert.Equal(["Ground"], await NextAsync(default));
        Assert.Equal(["Ground", "City/Tower"], await NextAsync(default, reach: 195));

        level.SetLevel("city");
        Assert.Equal(["Tower"], await NextAsync(default));

        async Task<string[]> NextAsync(Vector3 camera, f32 reach = 0)
        {
            var started = Stopwatch.GetTimestamp();
            while (true)
            {
                if (level.Update(camera, reach) is { } set) return [.. set.Triggers.Select(trigger => trigger.Name)];
                Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(20), "Nothing changed in 20 s.");
                await Task.Delay(1, TestContext.Current.CancellationToken);
            }
        }
    }

    private static LevelCollisionData Level(string trigger, params LevelSubLevel[] streamed) =>
        new([], [], [new LevelTriggerVolume(trigger, default, Quaternion.Identity, Vector3.One)], streamed);

    private sealed class Source : IAssetSource
    {
        private readonly Lock _lock = new();
        private AssetCatalog? _catalog;
        private IAssetRevisionListener? _listener;

        public IBlobStore Blobs { get; } = new MemoryBlobStore();

        public void Publish(params (string Key, LevelCollisionData Data)[] levels)
        {
            var session = new CookSession(Blobs);
            foreach (var (key, data) in levels)
                session.Add(new AssetEntry(AssetId.FromKey($"{key}/level"), AssetType.Level, key,
                    [session.WriteBlob(AssetChannels.Collision, 0, MemoryPackSerializer.Serialize(data))], []));
            lock (_lock) _catalog = session.BuildCatalog(_catalog);
            _listener?.OnRevision(_catalog.Revision, session.Entries.Select(entry => entry.Id).ToHashSet());
        }

        public Task<AssetClosure> LoadAsync(AssetId root, u64 revision, AssetChannels channels,
            Func<AssetBlob, bool>? select = null, CancellationToken token = default)
        {
            lock (_lock) return Task.FromResult(_catalog!.ResolveClosure(root, channels));
        }

        public void Follow(IAssetRevisionListener listener) => _listener = listener;
        public void Unfollow(IAssetRevisionListener listener) => _listener = null;
    }
}
