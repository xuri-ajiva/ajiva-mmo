using System.Buffers.Binary;
using System.Security.Cryptography;
using MemoryPack;

namespace Engine.Common.Core.Assets;

/// <summary>
/// SHA-256 of a blob's bytes. Blobs are immutable and addressed by this hash, so it is also the cache key and the
/// integrity check after a download. The four words hold the digest big-endian, so <see cref="ToString"/> prints the
/// usual hex form.
/// </summary>
[MemoryPackable]
public readonly partial record struct BlobHash(u64 W0, u64 W1, u64 W2, u64 W3)
{
    public const i32 Size = SHA256.HashSizeInBytes;

    public static BlobHash Compute(ReadOnlySpan<u8> data)
    {
        Span<u8> digest = stackalloc u8[Size];
        SHA256.HashData(data, digest);
        return FromDigest(digest);
    }

    /// <param name="digest">Exactly <see cref="Size"/> bytes.</param>
    public static BlobHash FromDigest(ReadOnlySpan<u8> digest)
    {
        if (digest.Length != Size)
            throw new ArgumentException($"A SHA-256 digest has {Size} bytes, not {digest.Length}.", nameof(digest));
        return new BlobHash(
            BinaryPrimitives.ReadUInt64BigEndian(digest),
            BinaryPrimitives.ReadUInt64BigEndian(digest[8..]),
            BinaryPrimitives.ReadUInt64BigEndian(digest[16..]),
            BinaryPrimitives.ReadUInt64BigEndian(digest[24..]));
    }

    public void CopyTo(Span<u8> destination)
    {
        BinaryPrimitives.WriteUInt64BigEndian(destination, W0);
        BinaryPrimitives.WriteUInt64BigEndian(destination[8..], W1);
        BinaryPrimitives.WriteUInt64BigEndian(destination[16..], W2);
        BinaryPrimitives.WriteUInt64BigEndian(destination[24..], W3);
    }

    /// <summary>64 lowercase hex digits.</summary>
    public override string ToString()
    {
        Span<u8> digest = stackalloc u8[Size];
        CopyTo(digest);
        return Convert.ToHexStringLower(digest);
    }

    public static BlobHash Parse(ReadOnlySpan<char> hex)
    {
        if (!TryParse(hex, out var hash))
            throw new FormatException($"'{hex}' is not {Size * 2} hex digits.");
        return hash;
    }

    public static bool TryParse(ReadOnlySpan<char> hex, out BlobHash hash)
    {
        Span<u8> digest = stackalloc u8[Size];
        if (hex.Length != Size * 2 || Convert.FromHexString(hex, digest, out _, out var written) !=
            System.Buffers.OperationStatus.Done || written != Size)
        {
            hash = default;
            return false;
        }

        hash = FromDigest(digest);
        return true;
    }
}
