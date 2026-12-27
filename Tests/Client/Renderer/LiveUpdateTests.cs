using Engine.Client.Renderer;
using System.Collections.Concurrent;
using System.Numerics;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Engine.Client.Renderer.Instancing;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Assets;
using MemoryPack;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Engine.Server.Core.Assets.Cooking;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.Renderer;

/// <summary>
/// A level and entity looks following new catalog revisions, on a real device with the frame stages run by hand. The
/// assets are cooked from a model with two materials.
/// </summary>
public sealed class LiveUpdateTests : IAsyncLifetime
{
    private const string Model = """
                                 mtllib model.mtl
                                 v 0 0 0
                                 v 1 0 0
                                 v 0 1 0
                                 v 0 0 1
                                 vt 0 0
                                 vn 0 0 1
                                 o Front
                                 usemtl Red
                                 f 1/1/1 2/1/1 3/1/1
                                 o Side
                                 usemtl Blue
                                 f 1/1/1 3/1/1 4/1/1
                                 """;

    private static readonly AssetId Red = AssetId.FromKey("test/material/Red"), Blue = AssetId.FromKey("test/material/Blue");

    private readonly string _folder = Directory.CreateTempSubdirectory("ajiva-live-").FullName;
    private readonly Source _source = new();
    private ServiceProvider _services = null!;
    private Scene _scene = null!;

    public async ValueTask InitializeAsync()
    {
        _services = new ServiceCollection()
            .AddLogging()
            .AddMetrics()
            .AddWebGpu(new ConfigurationBuilder().AddInMemoryCollection([new("Gpu:BreakOnGpuError", "false")]).Build(),
                [.. DawnFeatures.ForMultiThreadedDevice, FeatureName.TextureCompressionBC])
            .AddSingleton<ResourceManager>()
            .AddSingleton<IAssetSource>(_source)
            .AddSingleton<Scene>()
            .BuildServiceProvider();
        try
        {
            await _services.GetRequiredService<GpuContextHost>().StartingAsync(Token);
        }
        catch (GpuUnavailableException e)
        {
            Assert.Skip($"No Dawn adapter: {e.Message}");
        }

        var loader = _services.GetRequiredService<ResourceManager>();
        await loader.StartingAsync(Token);
        await loader.StartAsync(Token);
        _scene = _services.GetRequiredService<Scene>();
    }

    public async ValueTask DisposeAsync()
    {
        await _services.GetRequiredService<GpuContextHost>().StoppedAsync(CancellationToken.None);
        await _services.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Cooks the model with Red's red channel at <paramref name="red"/> and publishes it.</summary>
    private void Publish(string red, string model = Model)
    {
        File.WriteAllText(Path.Combine(_folder, "model.obj"), model);
        File.WriteAllText(Path.Combine(_folder, "model.mtl"), $"newmtl Red\nKd {red} 0 0\nnewmtl Blue\nKd 0 0 1\n");
        var session = new CookSession(_source.Blobs);
        new ModelCooker(session, new SourceFiles(_folder), null, NullLogger.Instance).Cook(
            Path.Combine(_folder, "model.obj"),
            new ModelCookOptions("test", SceneVertex.Layout, 1, new TextureCookOptions(0)));
        _source.Publish(session);
    }

    /// <summary>Runs frames until <paramref name="done"/>.</summary>
    private async Task FramesUntilAsync(Func<bool> done)
    {
        var started = Stopwatch.GetTimestamp();
        while (!done())
        {
            Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(20), "Nothing arrived in 20 s.");
            Frame();
            await Task.Delay(1, Token);
        }
    }

    private void Frame()
    {
        _services.GetRequiredService<GpuUploadQueue>().RunFrame();
        _services.GetRequiredService<GpuRetireQueue>().Flush();
    }

    private float[] DrawnRed() => [.. _scene.RenderableInstances.Meshes
        .Select(draw => draw.Material.BaseColorFactorRef.X).Order()];

    private bool LevelIsAt(ulong revision) =>
        _scene.AssetLevel is { Phase: LevelLoadPhase.Loaded } level && level.Revision == revision && _scene.PendingUploads == 0;

    [Fact]
    public async Task A_level_swaps_to_a_revision_that_changes_it_and_reuses_what_stayed_the_same()
    {
        Publish("1");
        _scene.LoadLevel("test");
        await FramesUntilAsync(() => LevelIsAt(1));
        var before = _scene.RenderableInstances;
        var meshes = before.Meshes.Select(draw => draw.Mesh.Data).ToHashSet();
        Assert.Equal([0f, 1f], DrawnRed());

        Publish("0.5");
        await FramesUntilAsync(() => LevelIsAt(2));

        Assert.NotSame(before, _scene.RenderableInstances);
        Assert.Equal([0f, 0.5f], DrawnRed());
        Assert.Equal(meshes, _scene.RenderableInstances.Meshes.Select(draw => draw.Mesh.Data).ToHashSet());
        Assert.All(_scene.RenderableInstances.Meshes, draw => Assert.False(draw.MeshPending));
    }

    [Fact]
    public async Task A_large_mesh_is_coarse_until_somebody_looks_closely()
    {
        var (positions, triangles) = MeshletBuilderTests.Sphere(120);
        var obj = new StringBuilder("mtllib model.mtl\nusemtl Red\no Ball\n");
        foreach (var vertex in positions)
            obj.AppendLine(CultureInfo.InvariantCulture, $"v {vertex.Position.x} {vertex.Position.y} {vertex.Position.z}");
        foreach (var corners in triangles.Chunk(3))
            obj.AppendLine(CultureInfo.InvariantCulture, $"f {corners[0] + 1} {corners[1] + 1} {corners[2] + 1}");
        Publish("1", obj.ToString());
        _scene.LoadLevel("test");
        await FramesUntilAsync(() => LevelIsAt(1));

        var draw = Assert.Single(_scene.RenderableInstances.Meshes);
        var coarse = draw.Mesh.Geometry;
        Assert.InRange(coarse.MostDrawn, 1u, (uint)triangles.Length / 3 / 2);
        var details = _scene.Assets!.Details;
        await LookAsync(1e-6f);
        Assert.Equal(coarse, draw.Mesh.Geometry);
        var coarseBytes = details.State.Bytes;

        await LookAsync(1e6f);
        Assert.True(details.State.Bytes > coarseBytes);
        Assert.Equal(details.State.Bytes, Assert.Single(_scene.Assets.Snapshot()).GpuBytes);
        Assert.Same(draw, Assert.Single(_scene.RenderableInstances.Meshes));
        Assert.NotEqual(coarse.Meshlets, draw.Mesh.Geometry.Meshlets);
        Assert.InRange(draw.Mesh.Geometry.MostDrawn, (uint)triangles.Length / 3 * 9 / 10, (uint)triangles.Length / 3);

        details.Budget = coarseBytes;
        await LookAsync(1e6f);
        Assert.Equal(coarse.MostDrawn, draw.Mesh.Geometry.MostDrawn);
        Assert.Equal((coarseBytes, 1), (details.State.Bytes, details.State.Refused));
    }

    [Fact]
    public async Task A_texture_gains_and_loses_mips_and_keeps_the_others()
    {
        const int width = 1024, height = 512;
        var pixels = new byte[width * height * 4];
        new Random(1).NextBytes(pixels);
        var cooked = TextureCooker.Cook(pixels, width, height, TextureKind.Normal);
        var session = new CookSession(_source.Blobs);
        var entry = new AssetEntry(AssetId.FromKey("texture"), AssetType.Texture, "texture", cooked.Write(session), []);
        var header = TextureBlobHeader.Read(cooked.First, (ulong)cooked.First.Length);
        Assert.Equal(2u, header.LargeMips);

        var load = _scene.Assets!.TextureAsync(entry, Token);
        await FramesUntilAsync(() => load.IsCompleted);
        using var texture = await load;
        await AssertShowsAsync(2);

        await LookAsync(1.5f * height / 4); // A texel of the 256 wide mip covers 1.5 pixels, and one of the next 0.75.
        await AssertShowsAsync(1);
        await LookAsync(width);
        await AssertShowsAsync(0);

        _scene.Assets.Details.Budget = header.BytesFrom(1);
        await LookAsync(width);
        await AssertShowsAsync(1);
        _scene.Assets.Details.Budget = ulong.MaxValue;
        await LookAsync(width);
        await AssertShowsAsync(0);
        Assert.All(entry.Blobs, blob => Assert.Equal(blob.Variant == 0, _source.Blobs.Contains(blob.Hash)));

        async Task AssertShowsAsync(uint from)
        {
            Assert.Equal((header.MipCount - from, width >> (int)from), (texture.MipLevels, (int)texture.Size.Width));
            for (var level = from; level < header.MipCount; level++)
            {
                var expected = level < header.LargeMips
                    ? cooked.LargeMips[level]
                    : cooked.First.AsSpan((int)header.MipOffset(level), (int)header.MipBytes(level)).ToArray();
                Assert.Equal(expected, await ReadMipAsync(texture.Texture, header, level, level - from));
            }
        }
    }

    /// <summary>Lets the streamer load and drop until it has what is needed when everything is looked at like this.</summary>
    private async Task LookAsync(float sight)
    {
        var details = _scene.Assets!.Details;
        await FramesUntilAsync(() =>
        {
            details.BeginLook();
            foreach (var asset in details.Assets) asset.Sight = sight;
            details.Update();
            return !details.IsLoading && details.Assets.All(asset => asset.Loaded == asset.Target);
        });
    }

    private async Task<byte[]> ReadMipAsync(Texture texture, TextureBlobHeader header, uint level, uint mip)
    {
        var gpu = _services.GetRequiredService<ResourceManager>().Gpu;
        var (rowBytes, rows) = (header.BytesPerRow(level), header.RowCount(level));
        var stride = (rowBytes + 255) & ~255u;
        using var buffer = gpu.Device.CreateBuffer(new BufferDescriptor
            { Size = stride * rows, Usage = BufferUsage.MapRead | BufferUsage.CopyDst });
        using (var commands = gpu.Device.CreateCommandEncoder())
        {
            commands.CopyTextureToBuffer(new TexelCopyTextureInfo { Texture = texture, MipLevel = mip },
                new TexelCopyBufferInfo { Buffer = buffer, Layout = new TexelCopyBufferLayout { BytesPerRow = stride, RowsPerImage = rows } },
                CookedTexture.CopyExtent(header, level));
            commands.FinishAndSubmit(gpu.Queue);
        }

        Assert.Equal(MapAsyncStatus.Success, await buffer.MapAsync(MapMode.Read).WaitAsync(TimeSpan.FromSeconds(10), Token));
        var result = new byte[rowBytes * rows];
        buffer.GetConstMappedRange<byte>(0, (nuint)(stride * rows), bytes =>
        {
            for (var row = 0; row < rows; row++)
                bytes.Slice(row * (int)stride, (int)rowBytes).CopyTo(result.AsSpan(row * (int)rowBytes));
        });
        buffer.Unmap();
        return result;
    }

    [Fact]
    public async Task A_level_is_not_rebuilt_for_a_revision_with_the_same_content()
    {
        Publish("1");
        _scene.LoadLevel("test");
        await FramesUntilAsync(() => LevelIsAt(1));
        var before = _scene.RenderableInstances;

        Publish("1");
        await FramesUntilAsync(() => LevelIsAt(2));

        Assert.Same(before, _scene.RenderableInstances);
    }

    /// <summary>
    /// Publishes a world with nothing in it but <paramref name="cities"/>: copies of the cooked model with a lamp and a
    /// probe, each streamed in from 50 m.
    /// </summary>
    private async Task PublishWorldAsync(params (string Name, Vector3 Position)[] cities)
    {
        var model = await _source.LoadAsync(AssetId.FromKey("test/level"), 0, AssetChannels.Render, token: Token);
        var geometry = _scene.Assets!.Level(model.Assets.First(asset => asset.Id == model.Root)).Geometry;
        var session = new CookSession(_source.Blobs);
        Add("city", new LevelRenderData(geometry, null,
            [new LevelLight("Lamp", LevelLightKind.Point, new Vector3(0, 2, 0), -Vector3.UnitZ, Vector3.One, 1, 5)],
            [new LevelProbe("Room", default, Quaternion.Identity, new Vector3(10))], [], []),
            [.. model.Assets.Where(asset => asset.Id != model.Root).Select(asset => new AssetDependency(asset.Id, AssetChannels.Render))]);
        Add("world", new LevelRenderData(new StaticScene([], []), new LevelEnvironment(), [], [], [],
            [.. cities.Select(city => new LevelSubLevel(city.Name, AssetId.FromKey("city/level"), null, 0, city.Position,
                Quaternion.Identity, new Vector3(-10), new Vector3(10), 50, 60, [], null, Vector3.One))]), []);
        _source.Publish(session);

        void Add(string key, LevelRenderData data, AssetDependency[] needs) => session.Add(new AssetEntry(
            AssetId.FromKey($"{key}/level"), AssetType.Level, key,
            [session.WriteBlob(AssetChannels.Render, 0, MemoryPackSerializer.Serialize(data))], needs));
    }

    /// <summary>What the renderer does in every frame. No finer parts are asked for.</summary>
    private void LookFrom(Vector3 camera)
    {
        _scene.StreamLevels(camera);
        _scene.Assets!.Details.BeginLook();
        _scene.Assets.Details.Update();
    }

    private float[] DrawnAt() => [.. _scene.RenderableInstances.Meshes.Select(draw => draw.WorldBounds!.Value.Min.X).Order()];

    [Fact]
    public async Task Streamed_levels_come_and_go_with_the_camera_and_follow_the_catalog()
    {
        Publish("1");
        await PublishWorldAsync(("Near", default), ("Far", new Vector3(100, 0, 0)));
        _scene.LoadLevel("world");
        await FramesUntilAsync(() => LevelIsAt(2));
        Assert.True(_scene.IsStreaming, "Nobody looked yet what is near.");
        Assert.Empty(DrawnAt());

        await ShowsAsync(0, 0, 0);
        Assert.All(_scene.RenderableInstances.Meshes, draw => Assert.False(draw.MeshPending));
        Assert.Equal(["Near/Lamp"], _scene.CurrentLevelData!.Lights.Select(light => light.Name));
        var near = _scene.RenderableInstances.Meshes.ToArray();

        await ShowsAsync(50, 0, 0, 100, 100);
        Assert.Equal(new Vector3(100, 2, 0), _scene.CurrentLevelData.Lights[1].Position);
        Assert.Equal(["Near/Room", "Far/Room"], _scene.CurrentLevelData.Probes.Select(probe => probe.Name));
        Assert.Equal(4, _scene.RenderableInstances.Meshes.Select(draw => draw.Material.ObjectId).Distinct().Count());
        Assert.Equal(near, _scene.RenderableInstances.Meshes.Take(2));

        // The world changes, one city stays where it is: it isn't loaded again.
        var collection = _scene.RenderableInstances;
        await PublishWorldAsync(("Near", default), ("Far", new Vector3(101, 0, 0)));
        await FramesUntilAsync(() => _scene.RenderableInstances != collection);
        Assert.Equal(near, _scene.RenderableInstances.Meshes);
        await ShowsAsync(50, 0, 0, 101, 101);

        // A material of both changes.
        Publish("0.5");
        await FramesUntilAsync(() => DrawnRed() is [0, 0, 0.5f, 0.5f]);

        await ShowsAsync(-500);
        Assert.Empty(_scene.CurrentLevelData.Lights);
        await FramesUntilAsync(() => !_scene.IsStreaming);
        Frame();
        Assert.Empty(_scene.Assets!.Snapshot()); // nothing holds on to a mesh

        async Task ShowsAsync(float camera, params float[] drawn)
        {
            await FramesUntilAsync(() =>
            {
                LookFrom(new Vector3(camera, 0, 0));
                return !_scene.IsStreaming;
            });
            Assert.Equal(drawn, DrawnAt());
        }
    }

    [Fact]
    public async Task Leaving_a_level_ends_what_it_was_still_streaming()
    {
        Publish("1");
        await PublishWorldAsync(("City", default));
        _scene.LoadLevel("world");
        await FramesUntilAsync(() => LevelIsAt(2));
        LookFrom(default);
        _scene.UnloadLevel();
        for (var i = 0; i < 100; i++)
        {
            Frame();
            LookFrom(default);
            await Task.Delay(1, Token);
        }

        Assert.Empty(_scene.RenderableInstances.Meshes);
        Assert.Null(_scene.CurrentLevelData);
        Assert.False(_scene.IsStreaming);
    }

    [Fact]
    public async Task A_level_missing_from_the_catalog_loads_once_it_is_published()
    {
        _scene.LoadLevel("test");
        await FramesUntilAsync(() => _scene.AssetLevel is { Phase: LevelLoadPhase.Failed });

        Publish("1");
        await FramesUntilAsync(() => LevelIsAt(1));
    }

    [Fact]
    public async Task Entity_looks_swap_only_when_their_assets_changed()
    {
        Publish("1");
        var closure = await _source.LoadAsync(AssetId.FromKey("test/level"), 0, AssetChannels.Render, token: Token);
        var mesh = closure.Assets.First(asset => asset.Type == AssetType.Mesh).Id;
        using var looks = new EntityAppearances(_services.GetRequiredService<ResourceManager>(), _scene);
        looks.CreateDraw((mesh, Red)).Dispose();
        looks.CreateDraw((mesh, Blue)).Dispose();
        await FramesUntilAsync(() => looks.Version == 2);
        Assert.Equal(1f, RedOf(Red));

        Publish("0.5");
        await FramesUntilAsync(() => looks.Version == 3);
        for (var i = 0; i < 50; i++)
        {
            Frame();
            await Task.Delay(1, Token);
        }

        Assert.Equal(3u, looks.Version);
        Assert.Equal(0.5f, RedOf(Red));
        Assert.Equal(0f, RedOf(Blue));
        // Both looks and both revisions share the one mesh: a handle per look is left.
        Assert.Equal(2, Assert.Single(_scene.Assets!.Snapshot()).Handles);

        float RedOf(AssetId material)
        {
            using var draw = looks.CreateDraw((mesh, material));
            return draw.Material.BaseColorFactorRef.X;
        }
    }

    [Fact]
    public async Task Entities_show_a_previewed_material_at_once_even_if_it_was_never_published()
    {
        Publish("1");
        var closure = await _source.LoadAsync(AssetId.FromKey("test/level"), 0, AssetChannels.Render, token: Token);
        var mesh = closure.Assets.First(asset => asset.Type == AssetType.Mesh).Id;
        var unpublished = AssetId.FromKey("unpublished/material");
        using var looks = new EntityAppearances(_services.GetRequiredService<ResourceManager>(), _scene);
        looks.CreateDraw((mesh, Red)).Dispose();
        await FramesUntilAsync(() => !looks.HasLoading);

        var previews = _scene.Assets!.Previews;
        var version = looks.Version;
        previews.Show(Red, MaterialData.Default with { BaseColorFactor = new Vector4(0.25f, 0, 0, 1), DoubleSided = true });
        previews.Show(unpublished, MaterialData.Default with { BaseColorFactor = new Vector4(0.75f, 0, 0, 1), BaseColorTexture = AssetId.FromKey("missing") });
        Assert.NotEqual(version, looks.Version);
        Assert.Equal((0.25f, true, 0u), Look(Red));

        Look(unpublished);
        await FramesUntilAsync(() => !looks.HasLoading);
        Assert.Equal((0.75f, false, 0u), Look(unpublished));

        previews.Hide(Red);
        Look(Red);
        await FramesUntilAsync(() => !looks.HasLoading);
        Assert.Equal((1f, false, 0u), Look(Red));

        (float Red, bool DoubleSided, uint Textures) Look(AssetId material)
        {
            using var draw = looks.CreateDraw((mesh, material));
            return (draw.Material.BaseColorFactorRef.X, draw.DoubleSided, draw.Material.TextureFlags);
        }
    }

    /// <summary>
    /// An in-memory catalog that tells followers about every publish at once, and gets released blobs back when asked to.
    /// </summary>
    private sealed class Source : IAssetSource
    {
        private readonly Lock _lock = new();
        private readonly List<IAssetRevisionListener> _followers = [];
        private readonly ConcurrentDictionary<BlobHash, byte[]> _released = [];
        private AssetCatalog? _catalog;

        public IBlobStore Blobs { get; } = new MemoryBlobStore();

        public void Publish(CookSession session)
        {
            IAssetRevisionListener[] followers;
            AssetCatalog catalog;
            lock (_lock)
            {
                _catalog = catalog = session.BuildCatalog(_catalog);
                followers = [.. _followers];
            }

            foreach (var follower in followers)
                follower.OnRevision(catalog.Revision, session.Entries.Select(entry => entry.Id).ToHashSet());
        }

        public void Release(BlobHash blob)
        {
            if (!Blobs.TryGetBytes(blob, out var bytes)) return;
            _released[blob] = bytes.ToArray();
            Blobs.Delete(blob);
        }

        public Task FetchAsync(IEnumerable<BlobHash> blobs, CancellationToken token = default)
        {
            foreach (var blob in blobs)
            {
                if (!_released.TryRemove(blob, out var bytes)) continue;
                using var writer = Blobs.OpenWrite(blob);
                writer.Write(bytes);
                writer.Commit();
            }

            return Task.CompletedTask;
        }

        public Task<AssetClosure> LoadAsync(AssetId root, ulong revision, AssetChannels channels,
            Func<AssetBlob, bool>? select = null, CancellationToken token = default)
        {
            lock (_lock)
            {
                return _catalog is { } catalog && catalog.TryGet(root, out _)
                    ? Task.FromResult(catalog.ResolveClosure(root, channels))
                    : Task.FromException<AssetClosure>(new AssetLoadException($"{root} is not published."));
            }
        }

        public void Follow(IAssetRevisionListener listener)
        {
            lock (_lock) _followers.Add(listener);
        }

        public void Unfollow(IAssetRevisionListener listener)
        {
            lock (_lock) _followers.Remove(listener);
        }
    }
}
