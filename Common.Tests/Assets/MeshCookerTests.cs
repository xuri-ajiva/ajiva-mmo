using System.Buffers.Binary;
using System.Numerics;
using Common.Assets;
using Server.Common.Assets.Cooking;
using Xunit;

namespace Common.Tests.Assets;

public sealed class MeshCookerTests
{
    /// <summary>The layout of <c>PbrGBufferShader.Attributes</c>: five unpacked fields, 60 bytes.</summary>
    private static readonly VertexLayout PbrLayout = new(60,
    [
        new("Position", VertexElementFormat.Float32x3, 0),
        new("Tex0Coord", VertexElementFormat.Float32x2, 12),
        new("Tex1Coord", VertexElementFormat.Float32x2, 20),
        new("Normal", VertexElementFormat.Float32x3, 28),
        new("Tangent", VertexElementFormat.Float32x4, 44),
    ]);

    private static MeshSource Triangle(i32 vertexCount = 3) => new()
    {
        Name = "triangle",
        Positions = [.. Enumerable.Range(0, vertexCount).Select(i => new Vector3(i, i % 2, -i))],
        Normals = [.. Enumerable.Repeat(Vector3.UnitY, vertexCount)],
        TexCoords0 = [.. Enumerable.Range(0, vertexCount).Select(i => new Vector2(i * 0.5f, 1))],
        Indices = [0, 1, 2],
    };

    private static f32 F32(ReadOnlySpan<u8> blob, u64 offset) => BinaryPrimitives.ReadSingleLittleEndian(blob[(i32)offset..]);

    [Fact]
    public void The_layout_hash_is_stable_and_follows_every_field()
    {
        var same = new VertexLayout(60, [.. PbrLayout.Elements]);
        var moved = new VertexLayout(64, [.. PbrLayout.Elements]);
        var packed = new VertexLayout(60, [.. PbrLayout.Elements.Select(e =>
            e.Semantic == "Normal" ? e with { Format = VertexElementFormat.Snorm8x4 } : e)]);

        Assert.Equal(PbrLayout.Hash, same.Hash);
        Assert.NotEqual(PbrLayout.Hash, moved.Hash);
        Assert.NotEqual(PbrLayout.Hash, packed.Hash);
        Assert.Throws<ArgumentException>(() => new VertexLayout(56, [.. PbrLayout.Elements]));
    }

    [Fact]
    public void Vertices_are_written_in_the_shader_layout()
    {
        var blob = MeshCooker.CookRender(Triangle(), PbrLayout);

        var header = MeshBlobHeader.Read(blob, (u64)blob.Length);
        Assert.Equal((PbrLayout.Hash, 60u, 3u, 3u, IndexFormat.Uint16), (header.LayoutHash, header.Stride,
            header.VertexCount, header.IndexCount, header.IndexFormat));
        Assert.Equal(new Vector3(0, 0, -2), header.BoundsMin);
        Assert.Equal(new Vector3(2, 1, 0), header.BoundsMax);

        var second = header.VertexOffset + 60;
        Assert.Equal(1f, F32(blob, second)); // position.x
        Assert.Equal(0.5f, F32(blob, second + 12)); // uv0.x
        Assert.Equal(0.5f, F32(blob, second + 20)); // uv1 falls back to uv0
        Assert.Equal(1f, F32(blob, second + 32)); // normal.y
        Assert.Equal(1f, F32(blob, second + 44)); // missing tangent: +X
        Assert.Equal(1f, F32(blob, second + 56)); // handedness
        Assert.Equal(8u, header.PaddedIndexBytes); // 3 u16 indices padded to 4 bytes
    }

    [Fact]
    public void Packed_formats_are_encoded()
    {
        var layout = new VertexLayout(16,
        [
            new("Position", VertexElementFormat.Float32x2, 0),
            new("Normal", VertexElementFormat.Snorm8x4, 8),
            new("Tex0Coord", VertexElementFormat.Float16x2, 12),
        ]);

        var blob = MeshCooker.CookRender(Triangle(), layout);

        var second = MeshBlobHeader.Size + 16;
        Assert.Equal([0, 127, 0, 0], blob.AsSpan(second + 8, 4).ToArray());
        Assert.Equal((Half)0.5f, BinaryPrimitives.ReadHalfLittleEndian(blob.AsSpan(second + 12)));
    }

    [Fact]
    public void Large_meshes_get_32_bit_indices()
    {
        var mesh = Triangle(70_000);
        var blob = MeshCooker.CookRender(new MeshSource
        {
            Name = mesh.Name, Positions = mesh.Positions, Normals = mesh.Normals, Indices = [0, 1, 69_999],
        }, PbrLayout);

        var header = MeshBlobHeader.Read(blob, (u64)blob.Length);
        Assert.Equal(IndexFormat.Uint32, header.IndexFormat);
        Assert.Equal(69_999u, BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan((i32)header.IndexOffset + 8)));
    }

    [Fact]
    public void Unknown_semantics_and_broken_meshes_are_rejected()
    {
        var layout = new VertexLayout(12, [new("Wobble", VertexElementFormat.Float32x3, 0)]);

        Assert.Throws<NotSupportedException>(() => MeshCooker.CookRender(Triangle(), layout));
        Assert.Throws<InvalidDataException>(() => MeshCooker.CookRender(new MeshSource
        {
            Name = "bad", Positions = [Vector3.Zero], Normals = [Vector3.UnitY], Indices = [0, 0, 1],
        }, PbrLayout));
    }

    [Fact]
    public void The_collision_blob_holds_positions_and_32_bit_indices()
    {
        var blob = MeshCooker.CookCollision(Triangle());

        var header = CollisionBlobHeader.Read(blob, (u64)blob.Length);
        Assert.Equal(new CollisionBlobHeader(3, 3), header);
        Assert.Equal(-2f, F32(blob, header.PositionOffset + 2 * 12 + 8));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan((i32)header.IndexOffset + 8)));
    }
}
