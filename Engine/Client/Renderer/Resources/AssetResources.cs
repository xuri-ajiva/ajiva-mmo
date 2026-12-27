using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Engine.Client.Renderer.Detail;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Assets;
using GlmSharp;
using Engine.Interception;
using MemoryPack;
using WebGpuSharp;

namespace Engine.Client.Renderer.Resources;

public enum AssetResourceKind { Texture, Mesh }

/// <summary>
/// A GPU resource held by <see cref="AssetResources"/>, for tools. <see cref="Handles"/> counts the handles given out
/// that are still alive, without the cache's own.
/// </summary>
public readonly record struct AssetResourceInfo(AssetId Id, BlobHash Blob, string Name, AssetResourceKind Kind, i32 Handles,
    u64 GpuBytes);

/// <summary>
/// GPU resources made from cooked blobs, one per blob: assets with the same content share one, and a new revision of an
/// asset with other content gets another, so both can be drawn while one replaces the other. The async getters return a
/// new handle the caller disposes; the cache keeps its own handle until <see cref="Trim"/> finds it unused or
/// <see cref="Dispose"/>.
/// Blobs are read and parsed on the thread pool; the GPU part goes through the <see cref="GpuUploadQueue"/>, which
/// decides when it runs. Concurrent requests for one blob share its load. Thread-safe.
/// A resource counts as loaded once it can be drawn; its finer levels of detail and larger mips come and go with
/// <see cref="Details"/>.
/// </summary>
[ExcludeFromInterception]
public sealed class AssetResources(ResourceManager loader, IAssetSource source, GpuUploadQueue uploads,
    AssetClientConfiguration? configuration = null) : IDisposable
{
    private readonly Lock _lock = new();
    private readonly Dictionary<BlobHash, Task<Cached<AjivaTexture>>> _textures = [];
    private readonly Dictionary<BlobHash, Task<Cached<PbrMesh>>> _meshes = [];

    /// <param name="Asset">What of it is loaded, for the asset it was first loaded for.</param>
    private sealed record Cached<T>(StreamedAsset Asset, T Resource) where T : IGpuResourceHandle;

    public IAssetSource Source { get; } = source;
    public MaterialPreviews Previews { get; } = new();

    public DetailStreamer Details { get; } = new(loader, configuration?.GpuMemory is { } megabytes ? (u64)megabytes << 20 : null);

    /// <summary>Accepts the blobs this renderer draws: render blobs, skin blobs, and meshes in the G-buffer layout.</summary>
    public static bool IsRenderBlob(AssetBlob blob) =>
        (blob.Channel & AssetChannels.Render) != 0 &&
        (blob.Variant == 0 || blob.Variant == SceneVertex.Layout.Hash || blob.Variant == MeshSkinData.BlobVariant);

    public async Task<AjivaTexture> TextureAsync(AssetEntry entry, CancellationToken token = default)
    {
        var blob = RenderBlob(entry);
        return await AcquireAsync(_textures, blob.Hash, () => UploadTextureAsync(entry, blob, token),
            cached => cached.Resource.Reference(), token);
    }

    public async Task<PbrMesh> MeshAsync(AssetEntry entry, CancellationToken token = default)
    {
        var blob = MeshBlob(entry);
        return await AcquireAsync(_meshes, blob.Hash, () => UploadMeshAsync(entry, blob, token),
            cached => new PbrMesh(cached.Resource.Data), token);
    }

    public MaterialData Material(AssetEntry entry) =>
        MemoryPackSerializer.Deserialize<MaterialData>(ReadAll(RenderBlob(entry)))
        ?? throw new InvalidDataException($"Material {entry.Name} is empty.");

    public LevelRenderData Level(AssetEntry entry) =>
        MemoryPackSerializer.Deserialize<LevelRenderData>(ReadAll(RenderBlob(entry)))
        ?? throw new InvalidDataException($"Level {entry.Name} is empty.");

    public async Task<AnimationClipData> AnimationClipAsync(AssetEntry entry, CancellationToken token = default)
    {
        var blob = RenderBlob(entry);
        if (!Source.Blobs.Contains(blob.Hash))
            await Source.FetchAsync([blob.Hash], token);
        using var bytes = PooledBlob.Read(Source.Blobs, blob);
        return MemoryPackSerializer.Deserialize<AnimationClipData>(bytes.Span)
               ?? throw new InvalidDataException($"Animation {entry.Name} is empty.");
    }

    /// <summary>The resources that finished loading, textures first.</summary>
    public List<AssetResourceInfo> Snapshot()
    {
        lock (_lock)
        {
            List<AssetResourceInfo> result = new(_textures.Count + _meshes.Count);
            Add(_textures, AssetResourceKind.Texture);
            Add(_meshes, AssetResourceKind.Mesh);
            return result;

            void Add<T>(Dictionary<BlobHash, Task<Cached<T>>> cache, AssetResourceKind kind) where T : IGpuResourceHandle
            {
                foreach (var (blob, load) in cache)
                {
                    if (!load.IsCompletedSuccessfully) continue;
                    var cached = load.Result;
                    result.Add(new AssetResourceInfo(cached.Asset.Entry.Id, blob, cached.Resource.Name, kind,
                        cached.Resource.References - 1, cached.Asset.Bytes(cached.Asset.Loaded)));
                }
            }
        }
    }

    /// <summary>Releases cached resources that nothing but the cache references any more.</summary>
    public void Trim()
    {
        lock (_lock)
        {
            TrimCache(_textures);
            TrimCache(_meshes);
        }

        static void TrimCache<T>(Dictionary<BlobHash, Task<Cached<T>>> cache) where T : IGpuResourceHandle
        {
            foreach (var (blob, load) in cache)
            {
                if (!load.IsCompletedSuccessfully || load.Result.Resource.References != 1) continue;
                cache.Remove(blob);
                load.Result.Resource.Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            DisposeCache(_textures);
            DisposeCache(_meshes);
        }

        // A load still running releases its resource once it completes.
        static void DisposeCache<T>(Dictionary<BlobHash, Task<Cached<T>>> cache) where T : IGpuResourceHandle
        {
            foreach (var load in cache.Values)
                load.ContinueWith(static done => done.Result.Resource.Dispose(), CancellationToken.None,
                    TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            cache.Clear();
        }
    }

    /// <summary>
    /// Returns a new handle for <paramref name="blob"/>, starting its load unless one is running or done. A failed or
    /// cancelled load leaves the cache, so the next request tries again.
    /// </summary>
    private async Task<T> AcquireAsync<T, TCached>(Dictionary<BlobHash, Task<Cached<TCached>>> cache, BlobHash blob,
        Func<Task<Cached<TCached>>> upload, Func<Cached<TCached>, T> reference, CancellationToken token)
        where TCached : IGpuResourceHandle
    {
        while (true)
        {
            Task<Cached<TCached>>? load;
            lock (_lock)
            {
                if (!cache.TryGetValue(blob, out load)) cache[blob] = load = Task.Run(() => Details.FirstAsync(upload), CancellationToken.None);
            }

            Cached<TCached> cached;
            try
            {
                cached = await load.WaitAsync(token);
            }
            catch (Exception e) when (load.IsFaulted || load.IsCanceled)
            {
                lock (_lock)
                {
                    if (cache.TryGetValue(blob, out var current) && current == load) cache.Remove(blob);
                }

                // Someone else's load was cancelled under us: ours still wants the asset.
                if (e is OperationCanceledException && !token.IsCancellationRequested) continue;
                throw;
            }

            lock (_lock)
            {
                // Trim may have released it between the await and the lock; then it loads again.
                if (cache.TryGetValue(blob, out var current) && current == load) return reference(cached);
            }
        }
    }

    private async Task<Cached<AjivaTexture>> UploadTextureAsync(AssetEntry entry, AssetBlob blob,
        CancellationToken token)
    {
        using var bytes = await ReadAsync(blob, token);
        var header = TextureBlobHeader.Read(bytes.Span, blob.ContentSize);
        var texture = await uploads.Upload(entry.Name, header.BytesFrom(header.LargeMips), () =>
        {
            var (gpuTexture, view) = CreateTexture(entry.Name, header, header.LargeMips);
            for (var level = header.LargeMips; level < header.MipCount; level++)
                WriteMip(gpuTexture, header, header.LargeMips, level,
                    bytes.Span.Slice((i32)header.MipOffset(level), (i32)header.MipBytes(level)));
            return AjivaTexture.FromData(new TextureData(loader, entry.Name, gpuTexture, view, SizeOf(header, header.LargeMips),
                TextureAspect.All, header.MipCount - header.LargeMips));
        }, token);
        var streamed = new StreamedTexture(this, entry, header, texture.Data);
        texture.Data.Detail = streamed;
        Details.Add(streamed);
        return new Cached<AjivaTexture>(streamed, texture);
    }

    /// <summary>A texture whose larger mips come and go.</summary>
    [ExcludeFromInterception]
    private sealed class StreamedTexture(AssetResources assets, AssetEntry entry, TextureBlobHeader header, TextureData data)
        : StreamedAsset(entry, header.BytesFrom(header.LargeMips), StepsOf(header))
    {
        protected internal override bool IsGone => data.IsDisposed;
        protected internal override IDisposable Keep() => AjivaTexture.FromData(data);

        /// <summary>
        /// A step for each large mip, smallest first. Without it, a pixel shows more than a texel once the next smaller
        /// mip's texels, of this part of the texture, look larger than one.
        /// </summary>
        private static DetailStep[] StepsOf(TextureBlobHeader header)
        {
            var steps = new DetailStep[header.LargeMips];
            for (var level = 0u; level < header.LargeMips; level++)
                steps[header.LargeMips - 1 - level] = new DetailStep(
                    (2u << (i32)level) / (f32)Math.Min(header.Width, header.Height), header.MipBytes(level));
            return steps;
        }

        /// <remarks>WebGPU can't add a mip to a texture, so this makes another and copies the mips that both have.</remarks>
        protected internal override async Task<Action> PrepareAsync(i32 target)
        {
            var (had, first) = (header.LargeMips - (u32)Loaded, header.LargeMips - (u32)target);
            var added = new PooledBlob[had > first ? had - first : 0];
            try
            {
                for (var i = 0u; i < added.Length; i++)
                    added[i] = await assets.ReadDetailAsync(header.LargeMip(Entry.Blobs, first + i));
                var (created, view) = await assets.Uploads.Upload(Entry.Name, Bytes(target) - Math.Min(Bytes(target), Bytes(Loaded)), () =>
                {
                    var created = assets.CreateTexture(Entry.Name, header, first);
                    for (var i = 0u; i < added.Length; i++)
                        assets.WriteMip(created.Texture, header, first, first + i, added[i].Span);
                    using var commands = assets.Device.CreateCommandEncoder();
                    for (var level = Math.Max(had, first); level < header.MipCount; level++)
                        commands.CopyTextureToTexture(
                            new TexelCopyTextureInfo { Texture = data.Texture, MipLevel = level - had },
                            new TexelCopyTextureInfo { Texture = created.Texture, MipLevel = level - first },
                            CookedTexture.CopyExtent(header, level));
                    commands.FinishAndSubmit(assets.Queue);
                    return created;
                });
                return () => data.Replace(created, view, SizeOf(header, first), header.MipCount - first);
            }
            finally
            {
                foreach (var mip in added) mip.Dispose();
            }
        }
    }

    private GpuUploadQueue Uploads => uploads;
    private SceneBuffers Buffers => loader.SceneBuffers;
    private Device Device => loader.Gpu.Device;
    private Queue Queue => loader.Gpu.Queue;

    private static Extent3D SizeOf(TextureBlobHeader header, u32 firstLevel) =>
        new(TextureBlobHeader.MipWidth(header.Width, firstLevel), TextureBlobHeader.MipHeight(header.Height, firstLevel), 1);

    /// <summary>An empty texture for the levels of <paramref name="header"/> from <paramref name="firstLevel"/> on.</summary>
    private (Texture Texture, TextureView View) CreateTexture(string name, TextureBlobHeader header, u32 firstLevel)
    {
        var (storage, display) = CookedTexture.Formats(header.Format);
        var texture = Device.CreateTexture(new TextureDescriptor
        {
            Label = name,
            Usage = TextureUsage.TextureBinding | TextureUsage.CopyDst | (header.LargeMips > 0 ? TextureUsage.CopySrc : 0),
            Dimension = TextureDimension.D2,
            Size = SizeOf(header, firstLevel),
            Format = storage,
            MipLevelCount = header.MipCount - firstLevel,
            SampleCount = 1,
            ViewFormats = storage == display ? [] : [display],
        });
        return (texture, texture.CreateView(new TextureViewDescriptor
        {
            Label = $"{name} - View",
            Format = storage,
            Dimension = TextureViewDimension.D2,
            Aspect = TextureAspect.All,
            BaseMipLevel = 0,
            MipLevelCount = header.MipCount - firstLevel,
            BaseArrayLayer = 0,
            ArrayLayerCount = 1,
        }));
    }

    private void WriteMip(Texture texture, TextureBlobHeader header, u32 firstLevel, u32 level, ReadOnlySpan<u8> data) =>
        Queue.WriteTexture(
            new TexelCopyTextureInfo { Texture = texture, MipLevel = level - firstLevel, Aspect = TextureAspect.All }, data,
            new TexelCopyBufferLayout { BytesPerRow = header.BytesPerRow(level), RowsPerImage = header.RowCount(level) },
            CookedTexture.CopyExtent(header, level));

    private async Task<Cached<PbrMesh>> UploadMeshAsync(AssetEntry entry,
        AssetBlob blob, CancellationToken token)
    {
        using var bytes = await ReadAsync(blob, token);
        var header = ReadMeshHeader(entry, blob, bytes);
        var meshlets = Meshlets(header, bytes);
        MeshSkinData? skinData = null;
        SkinVertex[]? skinVertices = null;
        MeshletMesh? meshletTemplate = null;
        var skinBlob = entry.Blobs.FirstOrDefault(b =>
            (b.Channel & AssetChannels.Render) != 0 && b.Variant == MeshSkinData.BlobVariant);
        if (skinBlob.Hash != default)
        {
            if (!Source.Blobs.Contains(skinBlob.Hash))
                await Source.FetchAsync([skinBlob.Hash], token);
            using var skinBytes = PooledBlob.Read(Source.Blobs, skinBlob);
            skinData = MemoryPackSerializer.Deserialize<MeshSkinData>(skinBytes.Span)
                       ?? throw new InvalidDataException($"Skin data for mesh {entry.Name} is empty.");
            if (skinData.VertexCount != header.VertexCount)
                throw new InvalidDataException(
                    $"Skin data for mesh {entry.Name} has {skinData.VertexCount} vertices, expected {header.VertexCount}.");

            skinVertices = new SkinVertex[skinData.VertexCount];
            for (var v = 0; v < skinData.VertexCount; v++)
            {
                var s = v * MeshSkinData.InfluencesPerVertex;
                skinVertices[v] = new SkinVertex(
                    new uvec4(skinData.JointIndices[s], skinData.JointIndices[s + 1],
                        skinData.JointIndices[s + 2], skinData.JointIndices[s + 3]),
                    new vec4(skinData.Weights[s], skinData.Weights[s + 1],
                        skinData.Weights[s + 2], skinData.Weights[s + 3]));
            }

            // Preserve unmutated meshlet topology before SceneBuffers.Upload rewrites offsets in-place.
            meshletTemplate = meshlets with
            {
                Meshlets = [.. meshlets.Meshlets], Runs = [.. meshlets.Runs], Vertices = [.. meshlets.Vertices],
            };
        }

        var gpuBytes = header.BlobBytes + (u64)(skinVertices?.Length ?? 0) * (u64)Unsafe.SizeOf<SkinVertex>();
        var mesh = await uploads.Upload(entry.Name, gpuBytes, () =>
        {
            SkinnedMeshInfo? skinInfo = null;
            if (skinData is not null && skinVertices is not null && meshletTemplate is not null)
            {
                var skinRange = loader.SceneBuffers.UploadSkinVertices(skinVertices);
                skinInfo = new SkinnedMeshInfo(skinData.Skeleton, skinRange, meshletTemplate);
            }

            return loader.CreatePbrMesh(entry.Name, Vertices(header, bytes), meshlets, skinInfo, header.TextureDensity);
        }, token);
        var streamed = new StreamedMesh(this, entry, blob, gpuBytes, header, mesh.Data);
        mesh.Data.Detail = streamed;
        Details.Add(streamed);
        return new Cached<PbrMesh>(streamed, mesh);
    }

    /// <summary>A mesh whose finer levels, if they are a blob of their own, come and go.</summary>
    [ExcludeFromInterception]
    private sealed class StreamedMesh(AssetResources assets, AssetEntry entry, AssetBlob first, u64 firstBytes,
        MeshBlobHeader header, PbrMeshData data) : StreamedAsset(entry, firstBytes, StepsOf(entry, header))
    {
        protected internal override bool IsGone => data.IsDisposed;
        protected internal override IDisposable Keep() => new PbrMesh(data);

        private static DetailStep[] StepsOf(AssetEntry entry, MeshBlobHeader header) =>
            header.DetailHash == 0 ? [] : [new DetailStep(header.FinestError, DetailBlob(entry).ContentSize)];

        private static AssetBlob DetailBlob(AssetEntry entry) =>
            entry.Blobs.First(blob => blob.Variant == MeshBlobHeader.DetailVariant(SceneVertex.Layout.Hash));

        protected internal override async Task<Action> PrepareAsync(i32 target)
        {
            using var firstBytes = await assets.ReadAsync(first, CancellationToken.None);
            MeshGeometry geometry;
            if (target == 0)
            {
                var meshlets = Meshlets(header, firstBytes);
                geometry = await assets.Uploads.Upload(Entry.Name, Bytes(0), () =>
                    assets.Buffers.Upload(Vertices(header, firstBytes), meshlets));
            }
            else
            {
                var blob = DetailBlob(Entry);
                using var bytes = await assets.ReadDetailAsync(blob);
                var detail = ReadMeshHeader(Entry, blob, bytes);
                var meshlets = Meshlets(detail, bytes, header, firstBytes);
                geometry = await assets.Uploads.Upload(Entry.Name, Bytes(1), () =>
                    assets.Buffers.Upload(Vertices(header, firstBytes), Vertices(detail, bytes), meshlets));
            }

            return () => data.Replace(geometry);
        }
    }

    private async Task<PooledBlob> ReadAsync(AssetBlob blob, CancellationToken token)
    {
        if (!Source.Blobs.Contains(blob.Hash)) await Source.FetchAsync([blob.Hash], token);
        return PooledBlob.Read(Source.Blobs, blob);
    }

    /// <summary>Like <see cref="ReadAsync"/>, for the large parts: once on the GPU they needn't be in memory too.</summary>
    private async Task<PooledBlob> ReadDetailAsync(AssetBlob blob)
    {
        for (var attempt = 1;; attempt++)
        {
            try
            {
                var bytes = await ReadAsync(blob, CancellationToken.None);
                Source.Release(blob.Hash);
                return bytes;
            }
            catch (AssetLoadException) when (attempt < 4 && !Source.Blobs.Contains(blob.Hash))
            {
                // An asset with the same part released it in between.
            }
        }
    }

    private static MeshBlobHeader ReadMeshHeader(AssetEntry entry, AssetBlob blob, PooledBlob bytes)
    {
        var header = MeshBlobHeader.Read(bytes.Span, blob.ContentSize);
        var layout = SceneVertex.Layout;
        return header.LayoutHash == layout.Hash && header.Stride == layout.Stride
            ? header
            : throw new InvalidDataException($"Mesh {entry.Name} was cooked for another vertex layout.");
    }

    private static ReadOnlySpan<SceneVertex> Vertices(MeshBlobHeader header, PooledBlob bytes) =>
        MemoryMarshal.Cast<u8, SceneVertex>(header.Vertices(bytes.Span));

    /// <summary>The meshlets of a mesh's first blob.</summary>
    private static MeshletMesh Meshlets(MeshBlobHeader header, PooledBlob bytes)
    {
        var mesh = Meshlets(header, bytes, default, bytes);
        // Without the finer levels, the finest there are must do at any distance.
        foreach (ref var meshlet in mesh.Meshlets.AsSpan())
            if (meshlet.Error <= header.FinestError) meshlet.Error = 0;
        foreach (ref var run in mesh.Runs.AsSpan())
            if (run.MinError <= header.FinestError) run.MinError = 0;
        return mesh;
    }

    /// <summary>The meshlets of a mesh's last blob after those of the first, if there are two.</summary>
    private static MeshletMesh Meshlets(MeshBlobHeader header, PooledBlob bytes, MeshBlobHeader first, PooledBlob firstBytes)
    {
        var hasFirst = first != default;
        return new MeshletMesh(
            [.. hasFirst ? first.Meshlets(firstBytes.Span) : [], .. header.Meshlets(bytes.Span)],
            [.. hasFirst ? first.Runs(firstBytes.Span) : [], .. header.Runs(bytes.Span)],
            [.. hasFirst ? first.MeshletVertices(firstBytes.Span) : [], .. header.MeshletVertices(bytes.Span)],
            [.. hasFirst ? first.Triangles(firstBytes.Span) : [], .. header.Triangles(bytes.Span)],
            header.MostDrawn, (header.BoundsMin + header.BoundsMax) / 2, header.Radius,
            (header.BoundsMax - header.BoundsMin) / 2);
    }

    private static AssetBlob MeshBlob(AssetEntry entry)
    {
        var layout = SceneVertex.Layout;
        var blob = entry.Blobs.FirstOrDefault(blob => (blob.Channel & AssetChannels.Render) != 0 && blob.Variant == layout.Hash);
        return blob.Hash != default
            ? blob
            : throw new InvalidDataException($"Mesh {entry.Name} has no render blob for the G-buffer layout {layout}.");
    }

    private static AssetBlob RenderBlob(AssetEntry entry) =>
        entry.Blobs.FirstOrDefault(blob => (blob.Channel & AssetChannels.Render) != 0) is { Hash: var hash } blob && hash != default
            ? blob
            : throw new InvalidDataException($"{entry.Type} {entry.Name} has no render blob.");

    private u8[] ReadAll(AssetBlob blob) => BlobContent.Read(Source.Blobs, blob);

    /// <summary>What is in a blob, either borrowed from an in-memory store or in a pooled array.</summary>
    private readonly struct PooledBlob(u8[]? rented, ReadOnlyMemory<u8> memory) : IDisposable
    {
        public ReadOnlySpan<u8> Span => memory.Span;

        public static PooledBlob Read(IBlobStore blobs, AssetBlob blob)
        {
            if (!blob.IsPacked && blobs.TryGetBytes(blob.Hash, out var direct))
                return new PooledBlob(null, direct);

            var array = ArrayPool<u8>.Shared.Rent((i32)blob.ContentSize);
            try
            {
                BlobContent.Read(blobs, blob, array);
                return new PooledBlob(array, array.AsMemory(0, (i32)blob.ContentSize));
            }
            catch
            {
                ArrayPool<u8>.Shared.Return(array);
                throw;
            }
        }

        public void Dispose()
        {
            if (rented is not null)
                ArrayPool<u8>.Shared.Return(rented);
        }
    }
}

/// <summary>How cooked textures map onto WebGPU.</summary>
public static class CookedTexture
{
    /// <summary>
    /// The format the texture is stored and sampled in, and the one to show it in UI with. Shaders sample sRGB
    /// textures through their sRGB format and get linear values. ImGui draws in screen colors, so it shows them
    /// through the UNORM twin, which hands over the stored screen values unchanged.
    /// </summary>
    public static (TextureFormat Storage, TextureFormat Display) Formats(TextureBlobFormat format) => format switch
    {
        TextureBlobFormat.Rgba8Unorm => (TextureFormat.RGBA8Unorm, TextureFormat.RGBA8Unorm),
        TextureBlobFormat.Rgba8UnormSrgb => (TextureFormat.RGBA8UnormSrgb, TextureFormat.RGBA8Unorm),
        TextureBlobFormat.Bc4RUnorm => (TextureFormat.BC4RUnorm, TextureFormat.BC4RUnorm),
        TextureBlobFormat.Bc5RgUnorm => (TextureFormat.BC5RGUnorm, TextureFormat.BC5RGUnorm),
        TextureBlobFormat.Bc7RgbaUnorm => (TextureFormat.BC7RGBAUnorm, TextureFormat.BC7RGBAUnorm),
        TextureBlobFormat.Bc7RgbaUnormSrgb => (TextureFormat.BC7RGBAUnormSrgb, TextureFormat.BC7RGBAUnorm),
        _ => throw new InvalidDataException($"Texture format {format} is not supported."),
    };

    /// <summary>
    /// The size of one mip level's copy. Block-compressed copies cover whole 4x4 blocks, so levels smaller than a
    /// block (2x2, 1x1) are copied as one block, which WebGPU requires.
    /// </summary>
    public static Extent3D CopyExtent(TextureBlobHeader header, u32 level)
    {
        var width = TextureBlobHeader.MipWidth(header.Width, level);
        var height = TextureBlobHeader.MipHeight(header.Height, level);
        return TextureBlobHeader.IsBlockCompressed(header.Format)
            ? new Extent3D((width + 3) & ~3u, (height + 3) & ~3u, 1)
            : new Extent3D(width, height, 1);
    }
}

/// <summary>Turns <see cref="MaterialData"/> into the shaders' material.</summary>
public static class PbrMaterials
{
    public const u32 BaseColorBit = 1, NormalBit = 2, MetallicRoughnessBit = 4, EmissiveBit = 8, OcclusionBit = 16;

    /// <summary>Shifting a texture bit by this marks the texture as sampled with the second UV set.</summary>
    public const i32 SecondUvShift = 8;

    /// <summary>Set in the object ids of the level's own draws; those of entities count from 1, see <see cref="Instancing.EntityDraws"/>.</summary>
    public const u32 LevelObject = 1u << 31;

    public static PbrMaterial ToUniform(MaterialData material, u32 materialId, u32 objectId)
    {
        var uniform = new PbrMaterial
        {
            MetallicFactor = material.MetallicFactor,
            RoughnessFactor = material.RoughnessFactor,
            OcclusionStrength = material.OcclusionStrength,
            MaterialId = materialId,
            NormalScale = material.NormalScale,
            TextureFlags = Flag(material.BaseColorTexture, BaseColorBit) | Flag(material.NormalTexture, NormalBit)
                           | Flag(material.MetallicRoughnessTexture, MetallicRoughnessBit)
                           | Flag(material.EmissiveTexture, EmissiveBit) | Flag(material.OcclusionTexture, OcclusionBit),
            AlphaCutoff = material.AlphaCutoff,
            AlphaMode = (u32)material.AlphaMode,
            ObjectId = objectId,
            Pattern = (u32)material.Pattern,
            PatternScale = material.PatternScale,
            Wetness = material.Wetness,
            Retroreflection = material.Retroreflection,
            Layers = material.HasLayers ? 1u : 0u,
            Clearcoat = material.Clearcoat,
            ClearcoatRoughness = material.ClearcoatRoughness,
            Iridescence = material.Iridescence,
            SheenRoughness = material.SheenRoughness,
            Strands = material.Strands,
            Knit = material.Knit,
            FilmThickness = material.FilmThickness,
            FilmVariation = material.FilmVariation,
        };
        uniform.SheenRef = material.Sheen;
        uniform.SubsurfaceRef = material.Subsurface;
        uniform.UnderColorRef = material.UnderColor;
        uniform.BaseColorFactorRef = material.BaseColorFactor;
        uniform.EmissiveFactorRef = material.EmissiveFactor * material.EmissiveStrength;
        return uniform;
    }

    /// <summary>
    /// The material of entities without assets: brown and rough, sampling the built-in default textures (the
    /// missing-texture pattern, a flat normal), so it is plain to see that it stands in for something.
    /// </summary>
    public static PbrMaterial Placeholder() => new()
    {
        BaseColorFactor = new vec4(0.4f, 0.2f, 0.1f, 1.0f), RoughnessFactor = 0.75f, OcclusionStrength = 1, ObjectId = 11, MaterialId = 2,
        NormalScale = 1, TextureFlags = BaseColorBit | NormalBit | MetallicRoughnessBit, AlphaCutoff = 0.5f,
    };

    private static u32 Flag(TextureRef texture, u32 bit) =>
        texture.IsEmpty ? 0 : texture.TexCoord == 0 ? bit : bit | bit << SecondUvShift;
}
