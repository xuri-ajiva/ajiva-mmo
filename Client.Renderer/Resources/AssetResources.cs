using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Client.Wgsl;
using Common.Assets;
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
public readonly record struct AssetResourceInfo(AssetId Id, string Name, AssetResourceKind Kind, i32 Handles, u64 GpuBytes);

/// <summary>
/// GPU resources made from cooked blobs, one per <see cref="AssetId"/>. Getters return a new handle the caller
/// disposes; the cache keeps its own handle until <see cref="Trim"/> finds it unused or <see cref="Dispose"/>.
/// Uploads run on the calling thread, which must not be the render thread (native Dawn's device lock lets loaders
/// write from their own threads). Thread-safe.
/// </summary>
[ExcludeFromInterception]
public sealed class AssetResources(ResourceManager loader, IAssetSource source) : IDisposable
{
    private readonly ConcurrentDictionary<AssetId, Cached<AjivaTexture>> _textures = new();
    private readonly ConcurrentDictionary<AssetId, Cached<AjivaMesh<PbrGBufferShader.Attributes>>> _meshes = new();

    private sealed record Cached<T>(T Resource, u64 GpuBytes);

    public IAssetSource Source { get; } = source;

    /// <summary>Accepts the blobs this renderer draws: render blobs, and of meshes only the G-buffer layout's variant.</summary>
    public static bool IsRenderBlob(AssetBlob blob) =>
        (blob.Channel & AssetChannels.Render) != 0 &&
        (blob.Variant == 0 || blob.Variant == PbrGBufferShader.AttributesLayout.Hash);

    public AjivaTexture Texture(AssetEntry entry)
    {
        var cached = _textures.GetOrAdd(entry.Id, _ => UploadTexture(entry));
        return cached.Resource.Reference();
    }

    public AjivaMesh<PbrGBufferShader.Attributes> Mesh(AssetEntry entry)
    {
        var cached = _meshes.GetOrAdd(entry.Id, _ => UploadMesh(entry));
        return new AjivaMesh<PbrGBufferShader.Attributes>(cached.Resource.Data);
    }

    public MaterialData Material(AssetEntry entry) =>
        MemoryPackSerializer.Deserialize<MaterialData>(ReadAll(RenderBlob(entry)))
        ?? throw new InvalidDataException($"Material {entry.Name} is empty.");

    public StaticScene Level(AssetEntry entry) =>
        MemoryPackSerializer.Deserialize<StaticScene>(ReadAll(RenderBlob(entry)))
        ?? throw new InvalidDataException($"Level {entry.Name} is empty.");

    /// <summary>Everything cached right now, textures first.</summary>
    public List<AssetResourceInfo> Snapshot()
    {
        List<AssetResourceInfo> result = new(_textures.Count + _meshes.Count);
        foreach (var (id, cached) in _textures)
            result.Add(new AssetResourceInfo(id, cached.Resource.Name, AssetResourceKind.Texture,
                Volatile.Read(ref cached.Resource.Data.RefCount) - 1, cached.GpuBytes));
        foreach (var (id, cached) in _meshes)
            result.Add(new AssetResourceInfo(id, cached.Resource.Name, AssetResourceKind.Mesh,
                Volatile.Read(ref cached.Resource.Data.RefCount) - 1, cached.GpuBytes));
        return result;
    }

    /// <summary>Releases cached resources that nothing but the cache references any more.</summary>
    public void Trim()
    {
        foreach (var (id, texture) in _textures)
        {
            if (Volatile.Read(ref texture.Resource.Data.RefCount) == 1 && _textures.TryRemove(id, out _))
                texture.Resource.Dispose();
        }

        foreach (var (id, mesh) in _meshes)
        {
            if (Volatile.Read(ref mesh.Resource.Data.RefCount) == 1 && _meshes.TryRemove(id, out _))
                mesh.Resource.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (var texture in _textures.Values) texture.Resource.Dispose();
        foreach (var mesh in _meshes.Values) mesh.Resource.Dispose();
        _textures.Clear();
        _meshes.Clear();
    }

    private Cached<AjivaTexture> UploadTexture(AssetEntry entry)
    {
        var blob = RenderBlob(entry);
        using var bytes = PooledBlob.Read(Source.Blobs, blob);
        var header = TextureBlobHeader.Read(bytes.Span, blob.Size);
        var (storage, view) = CookedTexture.Formats(header.Format);

        var texture = loader.Gpu.Device.CreateTexture(new TextureDescriptor
        {
            Label = entry.Name,
            Usage = TextureUsage.TextureBinding | TextureUsage.CopyDst,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(header.Width, header.Height, 1),
            Format = storage,
            MipLevelCount = header.MipCount,
            SampleCount = 1,
            ViewFormats = storage == view ? [] : [view],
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
                Label = $"{entry.Name} - View",
                Format = view,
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

        return new Cached<AjivaTexture>(AjivaTexture.FromData(new TextureData(loader, entry.Name, texture, textureView,
                new Extent3D(header.Width, header.Height, 1), TextureAspect.All, header.MipCount)),
            header.MipOffset(header.MipCount) - header.MipOffset(0));
    }

    private Cached<AjivaMesh<PbrGBufferShader.Attributes>> UploadMesh(AssetEntry entry)
    {
        var layout = PbrGBufferShader.AttributesLayout;
        var blob = entry.Blobs.FirstOrDefault(blob => (blob.Channel & AssetChannels.Render) != 0 && blob.Variant == layout.Hash);
        if (blob.Hash == default)
            throw new InvalidDataException($"Mesh {entry.Name} has no render blob for the G-buffer layout {layout}.");

        using var bytes = PooledBlob.Read(Source.Blobs, blob);
        var header = MeshBlobHeader.Read(bytes.Span, blob.Size);
        if (header.LayoutHash != layout.Hash || header.Stride != layout.Stride)
            throw new InvalidDataException($"Mesh {entry.Name} was cooked for another vertex layout.");

        var vertices = MemoryMarshal.Cast<u8, PbrGBufferShader.Attributes>(
            bytes.Span.Slice((i32)header.VertexOffset, (i32)header.VertexBytes));
        var indexBytes = bytes.Span.Slice((i32)header.IndexOffset, (i32)header.IndexBytes);
        var mesh = new AjivaMesh<PbrGBufferShader.Attributes>(header.IndexFormat == IndexFormat.Uint16
            ? loader.CreateMesh(entry.Name, vertices, MemoryMarshal.Cast<u8, u16>(indexBytes))
            : loader.CreateMesh(entry.Name, vertices, MemoryMarshal.Cast<u8, u32>(indexBytes)));
        return new Cached<AjivaMesh<PbrGBufferShader.Attributes>>(mesh, header.VertexBytes + header.IndexBytes);
    }

    private static AssetBlob RenderBlob(AssetEntry entry) =>
        entry.Blobs.FirstOrDefault(blob => (blob.Channel & AssetChannels.Render) != 0) is { Hash: var hash } blob && hash != default
            ? blob
            : throw new InvalidDataException($"{entry.Type} {entry.Name} has no render blob.");

    private u8[] ReadAll(AssetBlob blob)
    {
        using var stream = Source.Blobs.OpenRead(blob.Hash)
                           ?? throw new AssetLoadException($"Blob {blob.Hash} is not in the cache.");
        var bytes = new u8[blob.Size];
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>A whole blob in a pooled array.</summary>
    private readonly struct PooledBlob(u8[] array, i32 length) : IDisposable
    {
        public ReadOnlySpan<u8> Span => array.AsSpan(0, length);

        public static PooledBlob Read(IBlobStore blobs, AssetBlob blob)
        {
            using var stream = blobs.OpenRead(blob.Hash)
                               ?? throw new AssetLoadException($"Blob {blob.Hash} is not in the cache.");
            var array = ArrayPool<u8>.Shared.Rent((i32)blob.Size);
            try
            {
                stream.ReadExactly(array, 0, (i32)blob.Size);
                return new PooledBlob(array, (i32)blob.Size);
            }
            catch
            {
                ArrayPool<u8>.Shared.Return(array);
                throw;
            }
        }

        public void Dispose() => ArrayPool<u8>.Shared.Return(array);
    }
}

/// <summary>How cooked textures map onto WebGPU.</summary>
public static class CookedTexture
{
    /// <summary>
    /// The format the texture is stored in, and the one it is sampled through. The renderer lights in gamma space
    /// today (no linear-to-sRGB output step), like every texture it loaded before the asset system, so sRGB
    /// textures are sampled through their UNORM view. Once the output step exists, sample the sRGB format.
    /// </summary>
    public static (TextureFormat Storage, TextureFormat View) Formats(TextureBlobFormat format) => format switch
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

/// <summary>Turns <see cref="MaterialData"/> into the G-buffer shader's material uniform.</summary>
public static class PbrMaterials
{
    public const u32 BaseColorBit = 1, NormalBit = 2, MetallicRoughnessBit = 4, EmissiveBit = 8, OcclusionBit = 16;

    /// <summary>Shifting a texture bit by this marks the texture as sampled with the second UV set.</summary>
    public const i32 SecondUvShift = 8;

    public static PbrGBufferShader.PbrMaterialUniform ToUniform(MaterialData material, u32 materialId, u32 objectId)
    {
        var uniform = new PbrGBufferShader.PbrMaterialUniform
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

    private static u32 Flag(TextureRef texture, u32 bit) =>
        texture.IsEmpty ? 0 : texture.TexCoord == 0 ? bit : bit | bit << SecondUvShift;
}
