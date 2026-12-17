using System.Buffers.Binary;
using System.Numerics;

namespace Common.Assets;

public enum IndexFormat : u8
{
    Uint16 = 1,
    Uint32 = 2,
}

/// <summary>
/// Header of a cooked render mesh: this header, then <see cref="VertexCount"/> vertices in the layout
/// <see cref="LayoutHash"/> names (<see cref="VertexLayout"/>), then the indices, padded to a multiple of 4 bytes.
/// Both parts upload to GPU buffers as they are; the client never repacks.
/// </summary>
public readonly record struct MeshBlobHeader(
    u64 LayoutHash,
    u32 Stride,
    u32 VertexCount,
    u32 IndexCount,
    IndexFormat IndexFormat,
    Vector3 BoundsMin,
    Vector3 BoundsMax)
{
    /// <summary>"AMSH" little-endian.</summary>
    public const u32 Magic = 0x48534D41;

    public const u16 Version = 1;

    /// <summary>Magic, version, index format, padding, layout hash, stride, vertex and index count, bounds.</summary>
    public const i32 Size = 4 + 2 + 1 + 1 + 8 + 4 + 4 + 4 + 6 * 4;

    public u64 VertexBytes => (u64)Stride * VertexCount;
    public u64 IndexBytes => (u64)IndexCount * (IndexFormat == IndexFormat.Uint16 ? 2u : 4u);

    /// <summary>Index bytes rounded up to 4, as WebGPU buffer writes require.</summary>
    public u64 PaddedIndexBytes => (IndexBytes + 3) & ~3ul;

    public u64 VertexOffset => Size;
    public u64 IndexOffset => VertexOffset + VertexBytes;
    public u64 BlobBytes => IndexOffset + PaddedIndexBytes;

    public void Write(Span<u8> destination)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[4..], Version);
        destination[6] = (u8)IndexFormat;
        destination[7] = 0;
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..], LayoutHash);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[16..], Stride);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[20..], VertexCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[24..], IndexCount);
        BlobIO.WriteVector3(destination[28..], BoundsMin);
        BlobIO.WriteVector3(destination[40..], BoundsMax);
    }

    public static MeshBlobHeader Read(ReadOnlySpan<u8> source, u64 blobLength)
    {
        if (source.Length < Size || BinaryPrimitives.ReadUInt32LittleEndian(source) != Magic)
            throw new InvalidDataException("Not a mesh blob.");
        if (BinaryPrimitives.ReadUInt16LittleEndian(source[4..]) is var version && version != Version)
            throw new InvalidDataException($"Mesh blob version {version}, expected {Version}.");

        var header = new MeshBlobHeader(
            BinaryPrimitives.ReadUInt64LittleEndian(source[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[20..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[24..]),
            (IndexFormat)source[6],
            BlobIO.ReadVector3(source[28..]),
            BlobIO.ReadVector3(source[40..]));

        if (header.IndexFormat is not (IndexFormat.Uint16 or IndexFormat.Uint32))
            throw new InvalidDataException($"Unknown index format {(u8)header.IndexFormat}.");
        if (header.Stride == 0 || header.IndexCount % 3 != 0)
            throw new InvalidDataException("Mesh blob has no stride or an incomplete triangle.");
        if (header.BlobBytes != blobLength)
            throw new InvalidDataException($"Mesh blob is {blobLength} bytes, its header describes {header.BlobBytes}.");
        return header;
    }
}

/// <summary>
/// Header of a collision mesh: this header, then <see cref="VertexCount"/> positions (three f32 each), then
/// <see cref="IndexCount"/> u32 indices forming triangles. Kept apart from the render mesh so the physics format can
/// change on its own.
/// </summary>
public readonly record struct CollisionBlobHeader(u32 VertexCount, u32 IndexCount)
{
    /// <summary>"ACOL" little-endian.</summary>
    public const u32 Magic = 0x4C4F4341;

    public const u16 Version = 1;
    public const i32 Size = 4 + 2 + 2 + 4 + 4;

    public u64 PositionOffset => Size;
    public u64 IndexOffset => PositionOffset + (u64)VertexCount * 12;
    public u64 BlobBytes => IndexOffset + (u64)IndexCount * 4;

    public void Write(Span<u8> destination)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[4..], Version);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[6..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..], VertexCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..], IndexCount);
    }

    public static CollisionBlobHeader Read(ReadOnlySpan<u8> source, u64 blobLength)
    {
        if (source.Length < Size || BinaryPrimitives.ReadUInt32LittleEndian(source) != Magic)
            throw new InvalidDataException("Not a collision blob.");
        if (BinaryPrimitives.ReadUInt16LittleEndian(source[4..]) is var version && version != Version)
            throw new InvalidDataException($"Collision blob version {version}, expected {Version}.");

        var header = new CollisionBlobHeader(BinaryPrimitives.ReadUInt32LittleEndian(source[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[12..]));
        if (header.IndexCount % 3 != 0)
            throw new InvalidDataException("Collision blob has an incomplete triangle.");
        if (header.BlobBytes != blobLength)
            throw new InvalidDataException($"Collision blob is {blobLength} bytes, its header describes {header.BlobBytes}.");
        return header;
    }
}

internal static class BlobIO
{
    public static void WriteVector3(Span<u8> destination, Vector3 value)
    {
        BinaryPrimitives.WriteSingleLittleEndian(destination, value.X);
        BinaryPrimitives.WriteSingleLittleEndian(destination[4..], value.Y);
        BinaryPrimitives.WriteSingleLittleEndian(destination[8..], value.Z);
    }

    public static Vector3 ReadVector3(ReadOnlySpan<u8> source) => new(
        BinaryPrimitives.ReadSingleLittleEndian(source),
        BinaryPrimitives.ReadSingleLittleEndian(source[4..]),
        BinaryPrimitives.ReadSingleLittleEndian(source[8..]));
}
