using System.Buffers.Binary;
using System.Numerics;
using Common.Assets;

namespace Server.Common.Assets.Cooking;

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
    public static u8[] CookRender(MeshSource mesh, VertexLayout layout)
    {
        Validate(mesh);
        var writers = layout.Elements.Select(element => (element, Source(mesh, element.Semantic))).ToArray();

        var vertexCount = (u32)mesh.Positions.Length;
        var indexFormat = vertexCount <= 65536 ? IndexFormat.Uint16 : IndexFormat.Uint32;
        var (min, max) = Bounds(mesh.Positions);
        var header = new MeshBlobHeader(layout.Hash, layout.Stride, vertexCount, (u32)mesh.Indices.Length, indexFormat,
            min, max);

        var blob = new u8[header.BlobBytes];
        header.Write(blob);

        var vertices = blob.AsSpan((i32)header.VertexOffset, (i32)header.VertexBytes);
        for (var v = 0; v < vertexCount; v++)
        {
            var vertex = vertices.Slice(v * (i32)layout.Stride, (i32)layout.Stride);
            foreach (var (element, source) in writers)
                WriteElement(vertex[(i32)element.Offset..], element.Format, source(v));
        }

        var indices = blob.AsSpan((i32)header.IndexOffset, (i32)header.IndexBytes);
        for (var i = 0; i < mesh.Indices.Length; i++)
        {
            if (indexFormat == IndexFormat.Uint16)
                BinaryPrimitives.WriteUInt16LittleEndian(indices[(i * 2)..], (u16)mesh.Indices[i]);
            else
                BinaryPrimitives.WriteUInt32LittleEndian(indices[(i * 4)..], mesh.Indices[i]);
        }

        return blob;
    }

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

    public static (Vector3 Min, Vector3 Max) Bounds(Vector3[] positions)
    {
        var (min, max) = (new Vector3(f32.MaxValue), new Vector3(f32.MinValue));
        foreach (var p in positions)
        {
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }

        return (min, max);
    }
}
