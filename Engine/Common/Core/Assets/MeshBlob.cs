using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Engine.Common.Core.Assets;

/// <summary>
/// Header of a cooked render mesh: this header, then <see cref="VertexCount"/> vertices in the layout
/// <see cref="LayoutHash"/> names (<see cref="VertexLayout"/>), then the lists of a <see cref="MeshletMesh"/>:
/// meshlets, runs, their vertices and their triangles.
/// </summary>
/// <remarks>
/// A large mesh is stored in two blobs of this format. The first has its coarse levels and is drawable alone, with an
/// error of <see cref="FinestError"/>. The second (<see cref="DetailVariant"/>) has the rest, and each of its lists
/// continues that of the first.
/// </remarks>
/// <param name="MostDrawn">See <see cref="MeshletMesh"/>; the second blob has the number for both.</param>
/// <param name="FinestError">0 in the last blob of a mesh.</param>
/// <param name="Radius">Of a sphere around the mesh, centred on its bounds.</param>
/// <param name="DetailHash">
/// Part of the hash of the second blob, or 0 if there is none. With it the first, by which clients know the mesh, changes
/// whenever the second does.
/// </param>
/// <param name="TextureDensity">
/// How much of a texture a unit of the surface covers where it is stretched most, for either set of texture coordinates.
/// 1 means that a texture repeats once per unit. From this follows the mip a view needs.
/// </param>
public readonly record struct MeshBlobHeader(
    u64 LayoutHash,
    u32 Stride,
    u32 VertexCount,
    u32 MeshletCount,
    u32 RunCount,
    u32 MeshletVertexCount,
    u32 TriangleCount,
    u32 MostDrawn,
    f32 FinestError,
    Vector3 BoundsMin,
    Vector3 BoundsMax,
    f32 Radius,
    u64 DetailHash,
    Vector2 TextureDensity)
{
    /// <summary>"AMSH" little-endian.</summary>
    public const u32 Magic = 0x48534D41;

    public const u16 Version = 3;

    /// <summary>Magic, version, padding, layout hash, stride, six counts, error, bounds, radius, detail hash, density.</summary>
    public const i32 Size = 4 + 2 + 2 + 8 + 4 + 6 * 4 + 4 + 6 * 4 + 4 + 8 + 8;

    /// <summary>The <see cref="AssetBlob.Variant"/> of the second blob of a mesh whose first has the layout's hash.</summary>
    public static u64 DetailVariant(u64 layoutHash) => ~layoutHash;

    public u64 VertexBytes => (u64)Stride * VertexCount;

    public u64 VertexOffset => Size;
    public u64 MeshletOffset => VertexOffset + VertexBytes;
    public u64 RunOffset => MeshletOffset + (u64)MeshletCount * (u64)Unsafe.SizeOf<CookedMeshlet>();
    public u64 MeshletVertexOffset => RunOffset + (u64)RunCount * (u64)Unsafe.SizeOf<CookedMeshletRun>();
    public u64 TriangleOffset => MeshletVertexOffset + (u64)MeshletVertexCount * sizeof(u32);
    public u64 BlobBytes => TriangleOffset + (u64)TriangleCount * sizeof(u32);

    public ReadOnlySpan<u8> Vertices(ReadOnlySpan<u8> blob) => blob[(i32)VertexOffset..(i32)MeshletOffset];

    public ReadOnlySpan<CookedMeshlet> Meshlets(ReadOnlySpan<u8> blob) =>
        MemoryMarshal.Cast<u8, CookedMeshlet>(blob[(i32)MeshletOffset..(i32)RunOffset]);

    public ReadOnlySpan<CookedMeshletRun> Runs(ReadOnlySpan<u8> blob) =>
        MemoryMarshal.Cast<u8, CookedMeshletRun>(blob[(i32)RunOffset..(i32)MeshletVertexOffset]);

    public ReadOnlySpan<u32> MeshletVertices(ReadOnlySpan<u8> blob) =>
        MemoryMarshal.Cast<u8, u32>(blob[(i32)MeshletVertexOffset..(i32)TriangleOffset]);

    public ReadOnlySpan<u32> Triangles(ReadOnlySpan<u8> blob) =>
        MemoryMarshal.Cast<u8, u32>(blob[(i32)TriangleOffset..(i32)BlobBytes]);

    public void Write(Span<u8> destination)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination, Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..], Version);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..], LayoutHash);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[16..], Stride);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[20..], VertexCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[24..], MeshletCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[28..], RunCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[32..], MeshletVertexCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[36..], TriangleCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[40..], MostDrawn);
        BinaryPrimitives.WriteSingleLittleEndian(destination[44..], FinestError);
        BlobIO.WriteVector3(destination[48..], BoundsMin);
        BlobIO.WriteVector3(destination[60..], BoundsMax);
        BinaryPrimitives.WriteSingleLittleEndian(destination[72..], Radius);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[76..], DetailHash);
        BinaryPrimitives.WriteSingleLittleEndian(destination[84..], TextureDensity.X);
        BinaryPrimitives.WriteSingleLittleEndian(destination[88..], TextureDensity.Y);
    }

    public static MeshBlobHeader Read(ReadOnlySpan<u8> source, u64 blobLength)
    {
        if (source.Length < Size || BinaryPrimitives.ReadUInt32LittleEndian(source) != Magic)
            throw new InvalidDataException("Not a mesh blob.");
        if (BinaryPrimitives.ReadUInt16LittleEndian(source[4..]) is var version && version != Version)
            throw new InvalidDataException($"Mesh blob version {version}, expected {Version}. Cook the mesh again.");

        var header = new MeshBlobHeader(
            BinaryPrimitives.ReadUInt64LittleEndian(source[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[20..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[24..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[28..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[32..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[36..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[40..]),
            BinaryPrimitives.ReadSingleLittleEndian(source[44..]),
            BlobIO.ReadVector3(source[48..]),
            BlobIO.ReadVector3(source[60..]),
            BinaryPrimitives.ReadSingleLittleEndian(source[72..]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[76..]),
            new Vector2(BinaryPrimitives.ReadSingleLittleEndian(source[84..]), BinaryPrimitives.ReadSingleLittleEndian(source[88..])));

        if (header.Stride == 0) throw new InvalidDataException("Mesh blob has no stride.");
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
