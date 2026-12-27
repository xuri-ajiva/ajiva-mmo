using System.Diagnostics.Metrics;
using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.SpacialPartitioning;
using MemoryPack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Engine.Server.Core;
using Engine.Server.Core.SpacialPartitioning;
using Engine.Server.GameServer;
using Engine.Server.GameServer.Systems;
using Xunit;

namespace Tests.Server;

/// <summary>What a worker's world holds when loads of its level overlap or fail.</summary>
public sealed class LevelLoadTests
{
    private static readonly AssetId Town = LevelColliders.LevelAssetId("town");

    private readonly GatedSource _source = new();
    private readonly NServerEcs _world;
    private readonly PhysicsSystem _physics;

    public LevelLoadTests()
    {
        var grid = new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1));
        var area = new HyperAreaCoord(new ChunkCoord(-10, -10, -10, 0), new ChunkExtent(20, 20, 20, 1));
        var metrics = new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>();
        _world = new NServerEcs(new ServerMetrics(metrics));
        _world.Reset(grid, area);
        _physics = new PhysicsSystem(_world, new GameServerInstanceConfig
        {
            GridInfo = grid, InitialRegion = new RegionAssignment(new ServerId(1), area, 0),
        }, NullLogger<PhysicsSystem>.Instance, assets: _source);
    }

    [Fact]
    public async Task A_revision_during_a_switch_does_not_keep_what_the_switch_was_to_clear()
    {
        var leftover = _world.CreateEntity();
        _world.Position.Set(leftover, new Position(new Vector3(1, 1, 1)));
        _world.Place(leftover);

        _physics.LoadLevel("town", clearEntities: true);
        _physics.OnRevision(2, new HashSet<AssetId> { Town });
        _source.Open();

        await StepUntilAsync(() => _physics.Level is not null);
        Assert.False(_world.IsAlive(leftover));
    }

    [Fact]
    public async Task A_level_that_failed_to_load_is_tried_again_with_any_revision()
    {
        _source.Fails = true;
        _source.Open();
        _physics.LoadLevel("town");
        await StepUntilAsync(() => _source.Failed > 0);
        Assert.Null(_physics.Level);

        _source.Fails = false;
        await StepUntilAsync(() =>
        {
            _physics.OnRevision(2, new HashSet<AssetId> { AssetId.FromKey("something/else") });
            return _physics.Level is not null;
        });
    }

    private async Task StepUntilAsync(Func<bool> done)
    {
        var token = TestContext.Current.CancellationToken;
        for (var i = 0; i < 1000 && !done(); i++)
        {
            _physics.Step(0.05f);
            await Task.Delay(5, token);
        }

        Assert.True(done());
    }

    /// <summary>Has an empty level, once it is open.</summary>
    private sealed class GatedSource : IAssetSource
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly AssetEntry _level;
        private i32 _failed;

        public GatedSource()
        {
            _level = new AssetEntry(Town, AssetType.Level, "town",
            [
                Write(AssetChannels.Collision, new LevelCollisionData([], [], [])),
                Write(AssetChannels.Logic, new LevelLogicData([], [], [], new Dictionary<string, AssetId>(), [])),
            ], []);
        }

        public IBlobStore Blobs { get; } = new MemoryBlobStore();
        public bool Fails { get; set; }
        public i32 Failed => Volatile.Read(ref _failed);

        public void Open() => _open.SetResult();

        public async Task<AssetClosure> LoadAsync(AssetId root, u64 revision, AssetChannels channels,
            Func<AssetBlob, bool>? select = null, CancellationToken token = default)
        {
            await _open.Task.WaitAsync(token);
            if (!Fails) return new AssetClosure(1, root, channels, [_level]);
            Interlocked.Increment(ref _failed);
            throw new AssetLoadException("not there");
        }

        public void Follow(IAssetRevisionListener listener) { }
        public void Unfollow(IAssetRevisionListener listener) { }

        private AssetBlob Write<T>(AssetChannels channel, T data)
        {
            var bytes = MemoryPackSerializer.Serialize(data);
            using var writer = Blobs.OpenWrite();
            writer.Write(bytes);
            return new AssetBlob(channel, 0, writer.Commit(), (u64)bytes.Length);
        }
    }
}
