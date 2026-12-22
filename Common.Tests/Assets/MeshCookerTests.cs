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
        var (blob, detail) = MeshCooker.CookRender(Triangle(), PbrLayout);

        Assert.Null(detail);
        var header = MeshBlobHeader.Read(blob, (u64)blob.Length);
        Assert.Equal((PbrLayout.Hash, 60u, 3u), (header.LayoutHash, header.Stride, header.VertexCount));
        Assert.Equal(new Vector3(0, 0, -2), header.BoundsMin);
        Assert.Equal(new Vector3(2, 1, 0), header.BoundsMax);

        var second = header.VertexOffset + 60;
        Assert.Equal(1f, F32(blob, second)); // position.x
        Assert.Equal(0.5f, F32(blob, second + 12)); // uv0.x
        Assert.Equal(0.5f, F32(blob, second + 20)); // uv1 falls back to uv0
        Assert.Equal(1f, F32(blob, second + 32)); // normal.y
        Assert.Equal(1f, F32(blob, second + 44)); // missing tangent: +X
        Assert.Equal(1f, F32(blob, second + 56)); // handedness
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

        var blob = MeshCooker.CookRender(Triangle(), layout).Coarse;

        var second = MeshBlobHeader.Size + 16;
        Assert.Equal([0, 127, 0, 0], blob.AsSpan(second + 8, 4).ToArray());
        Assert.Equal((Half)0.5f, BinaryPrimitives.ReadHalfLittleEndian(blob.AsSpan(second + 12)));
    }

    [Fact]
    public void Meshlets_are_stored_with_the_vertices()
    {
        var blob = MeshCooker.CookRender(Triangle(), PbrLayout).Coarse;
        var header = MeshBlobHeader.Read(blob, (u64)blob.Length);

        var meshlet = Assert.Single(header.Meshlets(blob).ToArray());
        Assert.Equal((1u, 0u, 0f), (meshlet.TriangleCount, meshlet.Level, meshlet.Error));
        Assert.Equal((0u, 1u), (header.Runs(blob)[0].FirstMeshlet, header.Runs(blob)[0].MeshletCount));
        Assert.Equal([0u, 1u, 2u], header.MeshletVertices(blob).ToArray());
        Assert.Equal([0u | 1 << 8 | 2 << 16], header.Triangles(blob).ToArray());
    }

    [Fact]
    public void A_large_mesh_is_stored_in_two_blobs_that_continue_each_other()
    {
        var mesh = MeshLevelsTests.BumpyBall(120);
        var (coarse, detail) = MeshCooker.CookRender(mesh, PbrLayout);

        Assert.NotNull(detail);
        var first = MeshBlobHeader.Read(coarse, (u64)coarse.Length);
        var second = MeshBlobHeader.Read(detail, (u64)detail.Length);
        Assert.True(coarse.Length < detail.Length / 2, $"{coarse.Length} and {detail.Length} bytes");
        Assert.True(first.FinestError > 0);
        Assert.Equal(0, second.FinestError);
        Assert.Equal((u32)mesh.Positions.Length, first.VertexCount + second.VertexCount);
        Assert.All(first.MeshletVertices(coarse).ToArray(), vertex => Assert.InRange(vertex, 0u, first.VertexCount - 1));
        Assert.True(first.MostDrawn < second.MostDrawn / 4);

        // The original triangles, by where their corners are.
        var whole = new MeshletMesh([.. first.Meshlets(coarse), .. second.Meshlets(detail)], [],
            [.. first.MeshletVertices(coarse), .. second.MeshletVertices(detail)],
            [.. first.Triangles(coarse), .. second.Triangles(detail)], second.MostDrawn, default, 0, default);
        u8[] vertices = [.. first.Vertices(coarse), .. second.Vertices(detail)];
        var finest = MeshLevelsTests.Triangles(whole, whole.Meshlets.Where(m => m.Level == 0));
        Assert.Equal(mesh.Indices.Order().Select(i => mesh.Positions[i]).OrderBy(p => (p.X, p.Y, p.Z)),
            finest.SelectMany(t => (u32[])[t.A, t.B, t.C]).Select(Position).OrderBy(p => (p.X, p.Y, p.Z)));

        Vector3 Position(u32 vertex) => new(F32(vertices, vertex * 60ul), F32(vertices, vertex * 60ul + 4), F32(vertices, vertex * 60ul + 8));
    }

    [Fact]
    public void The_first_blob_changes_with_the_second()
    {
        var mesh = MeshLevelsTests.BumpyBall(120);
        var before = MeshCooker.CookRender(mesh, PbrLayout);
        mesh.TexCoords1![^1000] = new Vector2(5, 5);
        var after = MeshCooker.CookRender(mesh, PbrLayout);

        Assert.NotEqual(before.Detail!, after.Detail!);
        Assert.NotEqual(before.Coarse, after.Coarse); // Clients know a mesh by its first blob.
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
