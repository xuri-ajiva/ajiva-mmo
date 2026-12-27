using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Common.Core.Assets;

namespace Engine.Server.Core.Assets.Cooking;

/// <summary>One triangle mesh as imported, before it is fitted to a shader's vertex layout.</summary>
public sealed class MeshSource
{
    public required string Name { get; init; }
    public required Vector3[] Positions { get; init; }
    public Vector3[]? Normals { get; init; }

    /// <summary>XYZ tangent, W handedness (+1 or -1): bitangent = cross(normal, tangent) * W.</summary>
    public Vector4[]? Tangents { get; init; }

    public Vector2[]? TexCoords0 { get; init; }
    public Vector2[]? TexCoords1 { get; init; }
    public Vector4[]? Colors { get; init; }

    /// <summary>Triangle list.</summary>
    public required u32[] Indices { get; init; }

    /// <summary>
    /// How many times more it counts what its coarser levels lose. Above 1 for loose pieces such as leaves and needles:
    /// how far each is from what is left says little of how it looks when thousands are gone.
    /// </summary>
    public f32 DetailWorth { get; init; } = 1;

    /// <summary>Skeleton and per-vertex skin weights when this mesh is rigged; null for static meshes.</summary>
    public MeshSkinData? Skin { get; init; }
}

/// <summary>
/// Writes <see cref="MeshSource"/>s as render blobs in a shader's <see cref="VertexLayout"/> and as collision blobs.
/// Layout fields are filled by semantic (the shader's field name):
/// <c>Position</c>, <c>Normal</c>, <c>Tangent</c>, <c>Tex0Coord</c>, <c>Tex1Coord</c> and <c>Color</c>.
/// </summary>
public static class MeshCooker
{
    /// <summary>A mesh is stored in two blobs from this size on, if its coarse levels are much smaller.</summary>
    private const i32 SplitBytes = 256 * 1024;

    private const f64 FinestShare = 0.01;

    /// <summary>The render mesh with its levels of detail, in one or two blobs; see <see cref="MeshBlobHeader"/>.</summary>
    public static (u8[] Coarse, u8[]? Detail) CookRender(MeshSource mesh, VertexLayout layout)
    {
        Validate(mesh);
        var writers = layout.Elements.Select(element => (element, Source(mesh, element.Semantic))).ToArray();
        var bytes = (i64)mesh.Positions.Length * layout.Stride + (i64)mesh.Indices.Length * sizeof(u32);
        // Skin weights are a blob of their own, in the order of the vertices.
        var levels = MeshLevels.Build(mesh, split: bytes >= SplitBytes && mesh.Skin is null);
        var meshlets = levels.Mesh;

        // The vertices of the coarse levels come first. Vertices no triangle uses stay, at the end.
        var order = new i32[mesh.Positions.Length];
        var places = new i32[order.Length];
        Array.Fill(places, -1);
        var ordered = 0;
        if (levels.DetailMeshlet == meshlets.Meshlets.Length)
        {
            for (var v = 0; v < order.Length; v++) order[v] = places[v] = v;
        }
        else
        {
            foreach (var vertex in meshlets.Vertices)
                if (places[vertex] < 0) (places[vertex], order[ordered]) = (ordered++, (i32)vertex);
            for (var v = 0; v < places.Length; v++)
                if (places[v] < 0) (places[v], order[ordered]) = (ordered++, v);
            foreach (ref var vertex in meshlets.Vertices.AsSpan()) vertex = (u32)places[vertex];
        }

        var (min, max) = Bounds(mesh);
        var density = new Vector2(TextureDensity(mesh, mesh.TexCoords0), TextureDensity(mesh, mesh.TexCoords1 ?? mesh.TexCoords0));
        var end = new Part(order.Length, meshlets.Meshlets.Length, meshlets.Runs.Length, meshlets.Vertices.Length,
            meshlets.Triangles.Length);
        if (levels.DetailMeshlet == end.Meshlets) return (Write(default, end, meshlets.MostDrawn, 0, 0), null);

        var detail = meshlets.Meshlets[levels.DetailMeshlet];
        var coarseVertices = meshlets.Vertices.AsSpan(0, (i32)detail.FirstVertex);
        var middle = new Part((i32)coarseVertices.Max() + 1, levels.DetailMeshlet,
            meshlets.Runs.Count(run => run.FirstMeshlet < levels.DetailMeshlet), (i32)detail.FirstVertex, (i32)detail.FirstTriangle);
        var coarseDrawn = meshlets.Meshlets.Take(middle.Meshlets).Where(m => m.Error <= levels.CoarseError)
            .Sum(m => (i64)m.TriangleCount);
        var detailBlob = Write(middle, end, meshlets.MostDrawn, 0, 0);
        return (Write(default, middle, (u32)coarseDrawn, levels.CoarseError, BlobHash.Compute(detailBlob).W0), detailBlob);

        u8[] Write(Part from, Part to, u32 mostDrawn, f32 finestError, u64 detailHash)
        {
            var header = new MeshBlobHeader(layout.Hash, layout.Stride, (u32)(to.Vertices - from.Vertices),
                (u32)(to.Meshlets - from.Meshlets), (u32)(to.Runs - from.Runs),
                (u32)(to.MeshletVertices - from.MeshletVertices), (u32)(to.Triangles - from.Triangles), mostDrawn,
                finestError, min, max, meshlets.Radius, detailHash, density);
            var blob = new u8[header.BlobBytes];
            header.Write(blob);
            var vertices = blob.AsSpan((i32)header.VertexOffset, (i32)header.VertexBytes);
            for (var v = from.Vertices; v < to.Vertices; v++)
            {
                var vertex = vertices.Slice((v - from.Vertices) * (i32)layout.Stride, (i32)layout.Stride);
                foreach (var (element, source) in writers)
                    WriteElement(vertex[(i32)element.Offset..], element.Format, source(order[v]));
            }

            Copy(meshlets.Meshlets, from.Meshlets, to.Meshlets, header.MeshletOffset);
            Copy(meshlets.Runs, from.Runs, to.Runs, header.RunOffset);
            Copy(meshlets.Vertices, from.MeshletVertices, to.MeshletVertices, header.MeshletVertexOffset);
            Copy(meshlets.Triangles, from.Triangles, to.Triangles, header.TriangleOffset);
            return blob;

            void Copy<T>(T[] list, i32 first, i32 last, u64 offset) where T : unmanaged =>
                MemoryMarshal.AsBytes(list.AsSpan(first..last)).CopyTo(blob.AsSpan((i32)offset));
        }
    }

    /// <summary>A place in each list of a mesh.</summary>
    private readonly record struct Part(i32 Vertices, i32 Meshlets, i32 Runs, i32 MeshletVertices, i32 Triangles);

    public static u8[] CookCollision(MeshSource mesh)
    {
        Validate(mesh);
        var header = new CollisionBlobHeader((u32)mesh.Positions.Length, (u32)mesh.Indices.Length);
        var blob = new u8[header.BlobBytes];
        header.Write(blob);

        var positions = blob.AsSpan((i32)header.PositionOffset);
        for (var v = 0; v < mesh.Positions.Length; v++)
        {
            var p = mesh.Positions[v];
            BinaryPrimitives.WriteSingleLittleEndian(positions[(v * 12)..], p.X);
            BinaryPrimitives.WriteSingleLittleEndian(positions[(v * 12 + 4)..], p.Y);
            BinaryPrimitives.WriteSingleLittleEndian(positions[(v * 12 + 8)..], p.Z);
        }

        var indices = blob.AsSpan((i32)header.IndexOffset);
        for (var i = 0; i < mesh.Indices.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(indices[(i * 4)..], mesh.Indices[i]);
        return blob;
    }

    private static void Validate(MeshSource mesh)
    {
        var count = mesh.Positions.Length;
        if (count == 0) throw new InvalidDataException($"Mesh {mesh.Name} has no vertices.");
        if (mesh.Indices.Length == 0 || mesh.Indices.Length % 3 != 0)
            throw new InvalidDataException($"Mesh {mesh.Name} has {mesh.Indices.Length} indices, not whole triangles.");
        if (mesh.Indices.Any(i => i >= count))
            throw new InvalidDataException($"Mesh {mesh.Name} has an index past its {count} vertices.");
        foreach (var (name, length) in new (string, i32?)[]
                 {
                     ("normals", mesh.Normals?.Length), ("tangents", mesh.Tangents?.Length),
                     ("texture coordinates 0", mesh.TexCoords0?.Length),
                     ("texture coordinates 1", mesh.TexCoords1?.Length), ("colours", mesh.Colors?.Length),
                 })
        {
            if (length is { } n && n != count)
                throw new InvalidDataException($"Mesh {mesh.Name} has {n} {name} for {count} vertices.");
        }
    }

    /// <summary>The per-vertex value for a semantic, as up to four components; missing data gets a neutral value.</summary>
    private static Func<i32, Vector4> Source(MeshSource mesh, string semantic) => semantic switch
    {
        "Position" => v => new Vector4(mesh.Positions[v], 1),
        "Normal" => mesh.Normals is { } normals
            ? v => new Vector4(normals[v], 0)
            : throw new InvalidDataException($"Mesh {mesh.Name} has no normals."),
        "Tangent" => mesh.Tangents is { } tangents ? v => tangents[v] : _ => new Vector4(1, 0, 0, 1),
        "Tex0Coord" => mesh.TexCoords0 is { } uv0 ? v => new Vector4(uv0[v], 0, 0) : _ => Vector4.Zero,
        "Tex1Coord" => (mesh.TexCoords1 ?? mesh.TexCoords0) is { } uv1 ? v => new Vector4(uv1[v], 0, 0) : _ => Vector4.Zero,
        "Color" => mesh.Colors is { } colors ? v => colors[v] : _ => Vector4.One,
        _ => throw new NotSupportedException(
            $"Vertex semantic {semantic} is unknown to the mesh cooker (known: Position, Normal, Tangent, Tex0Coord, Tex1Coord, Color)."),
    };

    private static void WriteElement(Span<u8> destination, VertexElementFormat format, Vector4 value)
    {
        Span<f32> c = [value.X, value.Y, value.Z, value.W];
        switch (format)
        {
            case VertexElementFormat.Float32 or VertexElementFormat.Float32x2 or VertexElementFormat.Float32x3
                or VertexElementFormat.Float32x4:
                for (var i = 0; i < (i32)VertexLayout.SizeOf(format) / 4; i++)
                    BinaryPrimitives.WriteSingleLittleEndian(destination[(i * 4)..], c[i]);
                break;
            case VertexElementFormat.Float16x2 or VertexElementFormat.Float16x4:
                for (var i = 0; i < (i32)VertexLayout.SizeOf(format) / 2; i++)
                    BinaryPrimitives.WriteHalfLittleEndian(destination[(i * 2)..], (Half)c[i]);
                break;
            case VertexElementFormat.Unorm8x4:
                for (var i = 0; i < 4; i++) destination[i] = (u8)MathF.Round(Math.Clamp(c[i], 0, 1) * 255);
                break;
            case VertexElementFormat.Snorm8x4:
                for (var i = 0; i < 4; i++) destination[i] = (u8)(sbyte)MathF.Round(Math.Clamp(c[i], -1, 1) * 127);
                break;
            case VertexElementFormat.Unorm16x2 or VertexElementFormat.Unorm16x4:
                for (var i = 0; i < (i32)VertexLayout.SizeOf(format) / 2; i++)
                    BinaryPrimitives.WriteUInt16LittleEndian(destination[(i * 2)..],
                        (u16)MathF.Round(Math.Clamp(c[i], 0, 1) * 65535));
                break;
            case VertexElementFormat.Snorm16x2 or VertexElementFormat.Snorm16x4:
                for (var i = 0; i < (i32)VertexLayout.SizeOf(format) / 2; i++)
                    BinaryPrimitives.WriteInt16LittleEndian(destination[(i * 2)..],
                        (i16)MathF.Round(Math.Clamp(c[i], -1, 1) * 32767));
                break;
            default:
                throw new NotSupportedException($"The mesh cooker cannot write vertex format {format}.");
        }
    }

    /// <summary>A box around the triangles. Vertices that none uses don't count.</summary>
    public static (Vector3 Min, Vector3 Max) Bounds(MeshSource mesh)
    {
        var (min, max) = (new Vector3(f32.MaxValue), new Vector3(f32.MinValue));
        foreach (var index in mesh.Indices)
        {
            min = Vector3.Min(min, mesh.Positions[index]);
            max = Vector3.Max(max, mesh.Positions[index]);
        }

        return (min, max);
    }

    /// <summary>
    /// How much of a texture a unit of the surface covers (<see cref="MeshBlobHeader.TextureDensity"/>): the value that
    /// only <see cref="FinestShare"/> of the textured surface is below, so that a few stretched triangles don't make the
    /// whole mesh want finer textures. 0 if the texture is the same everywhere.
    /// </summary>
    private static f32 TextureDensity(MeshSource mesh, Vector2[]? texCoords)
    {
        if (texCoords is null) return 0;
        List<(f32 Density, f32 Area)> triangles = new(mesh.Indices.Length / 3);
        for (var i = 0; i < mesh.Indices.Length; i += 3)
        {
            var (a, b, c) = (mesh.Indices[i], mesh.Indices[i + 1], mesh.Indices[i + 2]);
            var (side, other) = (mesh.Positions[b] - mesh.Positions[a], mesh.Positions[c] - mesh.Positions[a]);
            var (uvSide, uvOther) = (texCoords[b] - texCoords[a], texCoords[c] - texCoords[a]);
            var doubleArea = Vector3.Cross(side, other).Length();
            var length = side.Length();
            if (doubleArea == 0 || MathF.Abs(uvSide.X * uvOther.Y - uvSide.Y * uvOther.X) < 1e-12f) continue;

            // Along the side and across it. The root mean square over all directions is at least what the sampler goes by.
            var along = uvSide / length;
            var across = (uvOther - along * (Vector3.Dot(side, other) / length)) * (length / doubleArea);
            triangles.Add((MathF.Sqrt((along.LengthSquared() + across.LengthSquared()) / 2), doubleArea));
        }

        triangles.Sort((x, y) => x.Density.CompareTo(y.Density));
        var below = triangles.Sum(triangle => (f64)triangle.Area) * FinestShare;
        foreach (var (density, area) in triangles)
            if ((below -= area) <= 0) return density;
        return 0;
    }
}
