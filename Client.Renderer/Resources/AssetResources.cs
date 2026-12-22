using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Client.WebGpu;
using Client.Wgsl;
using Common.Assets;
using GlmSharp;
using Interception;
using MemoryPack;
using WebGpuSharp;
using IndexFormat = Common.Assets.IndexFormat;

namespace Client.Renderer.Resources;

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
/// </summary>
[ExcludeFromInterception]
public sealed class AssetResources(ResourceManager loader, IAssetSource source, GpuUploadQueue uploads) : IDisposable
{
    private readonly Lock _lock = new();
    private readonly Dictionary<BlobHash, Task<Cached<AjivaTexture>>> _textures = [];
    private readonly Dictionary<BlobHash, Task<Cached<PbrMesh>>> _meshes = [];

    /// <param name="Asset">The asset it was first loaded for.</param>
    private sealed record Cached<T>(AssetId Asset, T Resource, u64 GpuBytes) where T : IGpuResourceHandle;

    public IAssetSource Source { get; } = source;
    public MaterialPreviews Previews { get; } = new();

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
                    result.Add(new AssetResourceInfo(cached.Asset, blob, cached.Resource.Name, kind,
                        cached.Resource.References - 1, cached.GpuBytes));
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
                if (!cache.TryGetValue(blob, out load)) cache[blob] = load = Task.Run(upload, CancellationToken.None);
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
        if (!Source.Blobs.Contains(blob.Hash))
            await Source.FetchAsync([blob.Hash], token);
        using var bytes = PooledBlob.Read(Source.Blobs, blob);
        var header = TextureBlobHeader.Read(bytes.Span, blob.Size);
        var gpuBytes = header.MipOffset(header.MipCount) - header.MipOffset(0);
        var texture = await uploads.Upload(entry.Name, gpuBytes, () => CreateTexture(entry.Name, header, bytes), token);
        return new Cached<AjivaTexture>(entry.Id, texture, gpuBytes);
    }

    private AjivaTexture CreateTexture(string name, TextureBlobHeader header, PooledBlob bytes)
    {
        var (storage, display) = CookedTexture.Formats(header.Format);
        var texture = loader.Gpu.Device.CreateTexture(new TextureDescriptor
        {
            Label = name,
            Usage = TextureUsage.TextureBinding | TextureUsage.CopyDst,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(header.Width, header.Height, 1),
            Format = storage,
            MipLevelCount = header.MipCount,
            SampleCount = 1,
            ViewFormats = storage == display ? [] : [display],
        });
        TextureView textureView;
        try
        {
            for (var level = 0u; level < header.MipCount; level++)
            {
                var data = bytes.Span.Slice((i32)header.MipOffset(level),
                    (i32)header.MipBytes(level));
                loader.Gpu.Queue.WriteTexture(
                    new TexelCopyTextureInfo { Texture = texture, MipLevel = level, Aspect = TextureAspect.All },
                    data,
                    new TexelCopyBufferLayout { BytesPerRow = header.BytesPerRow(level), RowsPerImage = header.RowCount(level) },
                    CookedTexture.CopyExtent(header, level));
            }

            textureView = texture.CreateView(new TextureViewDescriptor
            {
                Label = $"{name} - View",
                Format = storage,
                Dimension = TextureViewDimension.D2,
                Aspect = TextureAspect.All,
                BaseMipLevel = 0,
                MipLevelCount = header.MipCount,
                BaseArrayLayer = 0,
                ArrayLayerCount = 1,
            });
        }
        catch
        {
            texture.Destroy();
            texture.Dispose();
            throw;
        }

        return AjivaTexture.FromData(new TextureData(loader, name, texture, textureView,
            new Extent3D(header.Width, header.Height, 1), TextureAspect.All, header.MipCount));
    }

    private async Task<Cached<PbrMesh>> UploadMeshAsync(AssetEntry entry,
        AssetBlob blob, CancellationToken token)
    {
        var layout = SceneVertex.Layout;
        if (!Source.Blobs.Contains(blob.Hash))
            await Source.FetchAsync([blob.Hash], token);
        using var bytes = PooledBlob.Read(Source.Blobs, blob);
        var header = MeshBlobHeader.Read(bytes.Span, blob.Size);
        if (header.LayoutHash != layout.Hash || header.Stride != layout.Stride)
            throw new InvalidDataException($"Mesh {entry.Name} was cooked for another vertex layout.");

        var meshlets = BuildMeshlets(header, bytes);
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
            meshletTemplate = new MeshletMesh([.. meshlets.Meshlets], [.. meshlets.Vertices], [.. meshlets.Triangles],
                meshlets.Center, meshlets.Radius, meshlets.HalfExtents);
        }

        var gpuBytes = header.VertexBytes + (u64)(meshlets.Vertices.Length + meshlets.Triangles.Length) * sizeof(u32) +
                       (u64)meshlets.Meshlets.Length * (u64)Unsafe.SizeOf<Meshlet>() +
                       (u64)(skinVertices?.Length ?? 0) * (u64)Unsafe.SizeOf<SkinVertex>();
        var mesh = await uploads.Upload(entry.Name, gpuBytes, () =>
        {
            SkinnedMeshInfo? skinInfo = null;
            if (skinData is not null && skinVertices is not null && meshletTemplate is not null)
            {
                var skinRange = loader.SceneBuffers.UploadSkinVertices(skinVertices);
                skinInfo = new SkinnedMeshInfo(skinData.Skeleton, skinRange, meshletTemplate);
            }

            return loader.CreatePbrMesh(entry.Name, Vertices(header, bytes), meshlets, skinInfo);
        }, token);
        return new Cached<PbrMesh>(entry.Id, mesh, gpuBytes);
    }

    private static ReadOnlySpan<SceneVertex> Vertices(MeshBlobHeader header, PooledBlob bytes) =>
        MemoryMarshal.Cast<u8, SceneVertex>(bytes.Span.Slice((i32)header.VertexOffset, (i32)header.VertexBytes));

    private static MeshletMesh BuildMeshlets(MeshBlobHeader header, PooledBlob bytes)
    {
        var indexBytes = bytes.Span.Slice((i32)header.IndexOffset, (i32)header.IndexBytes);
        if (header.IndexFormat != IndexFormat.Uint16)
            return MeshletBuilder.Build(Vertices(header, bytes), MemoryMarshal.Cast<u8, u32>(indexBytes));

        var narrow = MemoryMarshal.Cast<u8, u16>(indexBytes);
        var rented = ArrayPool<u32>.Shared.Rent(narrow.Length);
        try
        {
            for (var i = 0; i < narrow.Length; i++) rented[i] = narrow[i];
            return MeshletBuilder.Build(Vertices(header, bytes), rented.AsSpan(0, narrow.Length));
        }
        finally
        {
            ArrayPool<u32>.Shared.Return(rented);
        }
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

    private ReadOnlySpan<u8> ReadAll(AssetBlob blob)
    {
        if (Source.Blobs.TryGetBytes(blob.Hash, out var memory))
            return memory.Span;
        using var stream = Source.Blobs.OpenRead(blob.Hash)
                           ?? throw new AssetLoadException($"Blob {blob.Hash} is not in the cache.");
        var bytes = new u8[blob.Size];
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>A whole blob either borrowed from an in-memory store or read into a pooled array.</summary>
    private readonly struct PooledBlob(u8[]? rented, ReadOnlyMemory<u8> memory) : IDisposable
    {
        public ReadOnlySpan<u8> Span => memory.Span;

        public static PooledBlob Read(IBlobStore blobs, AssetBlob blob)
        {
            if (blobs.TryGetBytes(blob.Hash, out var direct))
                return new PooledBlob(null, direct);

            using var stream = blobs.OpenRead(blob.Hash)
                               ?? throw new AssetLoadException($"Blob {blob.Hash} is not in the cache.");
            var array = ArrayPool<u8>.Shared.Rent((i32)blob.Size);
            try
            {
                stream.ReadExactly(array, 0, (i32)blob.Size);
                return new PooledBlob(array, array.AsMemory(0, (i32)blob.Size));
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
        };
        uniform.BaseColorFactorRef = material.BaseColorFactor;
        uniform.EmissiveFactorRef = material.EmissiveFactor * material.EmissiveStrength;
        return uniform;
    }

    /// <summary>
    /// The material of entities without assets: brown and rough, sampling the built-in default textures (the
    /// missing-texture pattern, a flat normal), so it is plain to see that it stands in for something.
    /// </summary>
    public static PbrMaterial Placeholder() => new(
        baseColorFactor: new vec4(0.4f, 0.2f, 0.1f, 1.0f), metallicFactor: 0, roughnessFactor: 0.75f,
        occlusionStrength: 1, objectId: 11, materialId: 2, emissiveFactor: new vec3(0), normalScale: 1,
        textureFlags: BaseColorBit | NormalBit | MetallicRoughnessBit, alphaCutoff: 0.5f, alphaMode: 0);

    private static u32 Flag(TextureRef texture, u32 bit) =>
        texture.IsEmpty ? 0 : texture.TexCoord == 0 ? bit : bit | bit << SecondUvShift;
}
