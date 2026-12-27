using System.Buffers;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Engine.Common.Core.Assets;

/// <summary>
/// Cooked blobs are packed with Zstandard where that makes them smaller (<see cref="AssetBlob.UnpackedSize"/>). Stores
/// and connections only see the packed bytes, which is also what the hash covers; what is in them is read here.
/// </summary>
public static partial class BlobContent
{
    // Higher levels take several times as long for a few percent, and unpack no faster.
    private const i32 Level = 9;

    /// <returns>Null if the content hardly gets smaller.</returns>
    public static u8[]? Pack(ReadOnlySpan<u8> content)
    {
        var packed = new u8[ZstandardEncoder.GetMaxCompressedLength(content.Length)];
        return ZstandardEncoder.TryCompress(content, packed, out var written, Level, 0) && written < content.Length * 0.95
            ? packed[..written]
            : null;
    }

    /// <exception cref="AssetLoadException">The store doesn't have the blob.</exception>
    /// <exception cref="InvalidDataException">It can't be unpacked.</exception>
    public static u8[] Read(IBlobStore store, AssetBlob blob)
    {
        var content = new u8[blob.ContentSize];
        Read(store, blob, content);
        return content;
    }

    /// <param name="content">Gets the first <see cref="AssetBlob.ContentSize"/> bytes filled.</param>
    /// <inheritdoc cref="Read(IBlobStore, AssetBlob)"/>
    public static void Read(IBlobStore store, AssetBlob blob, Span<u8> content)
    {
        content = content[..(i32)blob.ContentSize];
        if (store.TryGetBytes(blob.Hash, out var stored))
        {
            Unpack(blob, stored.Span, content);
            return;
        }

        using var stream = store.OpenRead(blob.Hash) ?? throw new AssetLoadException($"Blob {blob.Hash} is not in the cache.");
        if (!blob.IsPacked)
        {
            stream.ReadExactly(content);
            return;
        }

        var packed = ArrayPool<u8>.Shared.Rent((i32)blob.Size);
        try
        {
            stream.ReadExactly(packed, 0, (i32)blob.Size);
            Unpack(blob, packed.AsSpan(0, (i32)blob.Size), content);
        }
        finally
        {
            ArrayPool<u8>.Shared.Return(packed);
        }
    }

    private static void Unpack(AssetBlob blob, ReadOnlySpan<u8> stored, Span<u8> content)
    {
        if (!blob.IsPacked)
        {
            stored.CopyTo(content);
            return;
        }

        var unpacked = OperatingSystem.IsBrowser()
            ? (i64)Decompress(content, (nuint)content.Length, stored, (nuint)stored.Length)
            : ZstandardDecoder.TryDecompress(stored, content, out var written) ? written : -1;
        if (unpacked != content.Length)
            throw new InvalidDataException($"Blob {blob.Hash} doesn't unpack to its {content.Length} bytes.");
    }

    /// <summary>
    /// .NET leaves Zstandard out of its browser libraries, but ships it to link. An error is returned as a huge size.
    /// </summary>
    [LibraryImport("libzstd", EntryPoint = "ZSTD_decompress")]
    private static partial nuint Decompress(Span<u8> destination, nuint capacity, ReadOnlySpan<u8> source, nuint size);
}
