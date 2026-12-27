using Engine.Client.Renderer;
using Engine.Client.Renderer.ClientCommon;
using Engine.Client.Renderer.Instancing;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class RenderWorldTests
{
    [Fact]
    public void Scenes_sharing_AssetResources_use_the_same_gpu_cache_instance()
    {
        var uploads = new GpuUploadQueue();
        var loader = new ResourceManager(null!, new GpuRetireQueue(NullLogger<GpuRetireQueue>.Instance), NullLogger<ResourceManager>.Instance);
        var source = new StubAssetSource();
        var shared = new AssetResources(loader, source, uploads);

        var liveScene = new Scene(loader, uploads, source, shared);
        var shadowScene = new Scene(loader, uploads, source, shared);

        Assert.Same(shared, liveScene.Assets);
        Assert.Same(shared, shadowScene.Assets);
        Assert.NotSame(liveScene, shadowScene);
    }

    [Fact]
    public void RenderWorld_isolates_ecs_particles_and_dynamic_draws()
    {
        var uploads = new GpuUploadQueue();
        var loader = new ResourceManager(null!, new GpuRetireQueue(NullLogger<GpuRetireQueue>.Instance), NullLogger<ResourceManager>.Instance);
        var liveEcs = new NClientEcsWorld();
        var shadowEcs = new NClientEcsWorld();
        var liveScene = new Scene(loader, uploads);
        var shadowScene = new Scene(loader, uploads);

        using var live = new RenderWorld("Live", isLive: true, liveEcs, liveScene,
            new UnifiedRenderableInstanceCollectionBuilder(liveEcs, loader, liveScene), new FreeCamera());
        using var shadow = new RenderWorld("Prefab", isLive: false, shadowEcs, shadowScene,
            new UnifiedRenderableInstanceCollectionBuilder(shadowEcs, loader, shadowScene), new FreeCamera());

        var e = shadow.World.CreateEntity();
        Assert.Equal(1, shadow.World.EntityCount);
        Assert.Equal(0, live.World.EntityCount);
        Assert.NotSame(live.Particles, shadow.Particles);
        Assert.NotSame(live.DynamicInstances, shadow.DynamicInstances);
        Assert.NotSame(live.Camera, shadow.Camera);
        Assert.True(live.IsLive);
        Assert.False(shadow.IsLive);
    }

    private sealed class StubAssetSource : IAssetSource
    {
        public IBlobStore Blobs => throw new NotImplementedException();
        public Task<AssetClosure> LoadAsync(AssetId root, ulong revision, AssetChannels channels,
            Func<AssetBlob, bool>? select = null, CancellationToken token = default) => throw new NotImplementedException();
        public void Follow(IAssetRevisionListener listener) { }
        public void Unfollow(IAssetRevisionListener listener) { }
    }
}
