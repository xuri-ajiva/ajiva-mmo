using Engine.Client.Renderer.ClientCommon;
using System.Diagnostics;
using System.Numerics;
using Engine.Editor.Assets;
using Engine.Editor.Workspace;
using Engine.Client.Renderer;
using Engine.Client.Renderer.Instancing;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Microsoft.Extensions.Logging.Abstractions;
using Engine.Server.Core.Assets.Cooking;
using Xunit;

namespace Tests.Editor;

/// <summary>A shadow world without a GPU, and a catalog with the repository's own <c>Props/shapes.obj</c> and
/// <c>Props/crate-stack.prefab.json</c> cooked into it.</summary>
internal sealed class PreviewKit : IDisposable
{
    private readonly Source _source = new();
    private readonly ResourceManager _loader;

    public PreviewKit()
    {
        var session = new CookSession(_source.Blobs);
        var root = EditorPaths.FindContentRoot();
        var models = new ModelSources(session, new SourceFiles(root), null, new ModelCookOptions("", SceneVertex.Layout),
            NullLogger.Instance);
        Shapes = models.CookModel(Path.Combine(root, "Props", "shapes.obj")).Scene;
        Crates = new PrefabCooker(session, new Dictionary<AssetId, AssetType>(), models)
            .Cook(Path.Combine(root, "Props", "crate-stack.prefab.json"), "crate-stack");
        _source.Catalog = session.BuildCatalog(null);

        var uploads = new GpuUploadQueue();
        var loader = _loader = new ResourceManager(null!, new GpuRetireQueue(NullLogger<GpuRetireQueue>.Instance),
            NullLogger<ResourceManager>.Instance);
        var shared = new AssetResources(loader, _source, uploads);
        Assets = new PreviewAssets(shared, NullLogger.Instance);
        Previews = shared.Previews;
        Textures = new MaterialTextures(_source.Blobs, Previews, NullLogger.Instance);
        var world = new NClientEcsWorld();
        var scene = new Scene(loader, uploads);
        World = new RenderWorld("Test", isLive: false, world, scene,
            new UnifiedRenderableInstanceCollectionBuilder(world, loader, scene), new FreeCamera());
    }

    public RenderWorld World { get; }
    public PreviewAssets Assets { get; }
    public MaterialPreviews Previews { get; }
    public MaterialTextures Textures { get; }

    /// <summary>What <c>shapes.obj</c> is made of.</summary>
    public StaticScene Shapes { get; }

    /// <summary>The cooked <c>crate-stack.prefab.json</c>.</summary>
    public AssetId Crates { get; }

    public bool Contains(AssetId id) => _source.Catalog.TryGet(id, out _);

    /// <summary>A place for a level document whose references are relative to the repository's levels.</summary>
    public static string LevelPath => Path.Combine(EditorPaths.FindContentRoot(), "Levels", "test.level.json");

    /// <summary>A draw of a box, which can't reach a GPU.</summary>
    public PbrInstancedMeshBuffer Draw(Vector3 halfExtents, params IEnumerable<Matrix4x4> instances) =>
        new(new PbrMesh(new PbrMeshData(_loader, "Box", new MeshGeometry(default, default, default, default, 0, Vector3.Zero,
            halfExtents.Length(), halfExtents))), default, instances.Select(at =>
        {
            var instance = new SceneInstance();
            instance.SetTransform(at);
            return instance;
        }));

    /// <summary>Waits until a load finished after <paramref name="version"/>.</summary>
    public async Task LoadedAsync(i32 version)
    {
        var started = Stopwatch.GetTimestamp();
        while (Assets.Version == version)
        {
            Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(20), "Nothing loaded in 20 s.");
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
    }

    public void Dispose() => World.Dispose();

    private sealed class Source : IAssetSource
    {
        public MemoryBlobStore Blobs { get; } = new();
        public AssetCatalog Catalog { get; set; } = null!;
        IBlobStore IAssetSource.Blobs => Blobs;

        public Task<AssetClosure> LoadAsync(AssetId root, u64 revision, AssetChannels channels,
            Func<AssetBlob, bool>? select = null, CancellationToken token = default) =>
            Catalog.TryGet(root, out _)
                ? Task.FromResult(Catalog.ResolveClosure(root, channels))
                : Task.FromException<AssetClosure>(new AssetLoadException($"{root} is not cooked."));

        public void Follow(IAssetRevisionListener listener) { }
        public void Unfollow(IAssetRevisionListener listener) { }
    }
}
