using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Engine.Common.Core.Assets;

/// <summary>Vertex attribute formats; the names match WebGPU's <c>GPUVertexFormat</c> and the WGSL generator's.</summary>
public enum VertexElementFormat : u8
{
    None = 0,
    Uint8, Uint8x2, Uint8x4,
    Sint8, Sint8x2, Sint8x4,
    Unorm8, Unorm8x2, Unorm8x4,
    Snorm8, Snorm8x2, Snorm8x4,
    Uint16, Uint16x2, Uint16x4,
    Sint16, Sint16x2, Sint16x4,
    Unorm16, Unorm16x2, Unorm16x4,
    Snorm16, Snorm16x2, Snorm16x4,
    Float16, Float16x2, Float16x4,
    Float32, Float32x2, Float32x3, Float32x4,
    Uint32, Uint32x2, Uint32x3, Uint32x4,
    Sint32, Sint32x2, Sint32x3, Sint32x4,
    Unorm10_10_10_2,
    Snorm10_10_10_2,
    Unorm8x4BGRA,
}

/// <param name="Semantic">The shader's field name, for example <c>Position</c> or <c>Tex0Coord</c>.</param>
public readonly record struct VertexElement(string Semantic, VertexElementFormat Format, u32 Offset);

/// <summary>
/// The memory layout of one vertex buffer as a shader reads it. The WGSL generator emits one per vertex input struct
/// (<c>{Shader}.{Struct}Layout</c>); the mesh cooker writes vertices in exactly this layout, and
/// <see cref="Hash"/> lets the client check that a cooked mesh matches the compiled shader before uploading it as is.
/// </summary>
public sealed class VertexLayout
{
    public VertexLayout(u32 stride, IReadOnlyList<VertexElement> elements)
    {
        HashSet<string> semantics = [];
        foreach (var element in elements)
        {
            if (!semantics.Add(element.Semantic))
                throw new ArgumentException($"Semantic {element.Semantic} appears twice.", nameof(elements));
            if (element.Offset + SizeOf(element.Format) > stride)
                throw new ArgumentException($"{element.Semantic} ends past the stride {stride}.", nameof(elements));
        }

        Stride = stride;
        Elements = elements;
        Hash = ComputeHash(stride, elements);
    }

    public u32 Stride { get; }
    public IReadOnlyList<VertexElement> Elements { get; }

    /// <summary>Stable across processes and builds: derived from the stride, semantics, formats and offsets.</summary>
    public u64 Hash { get; }

    public bool TryGet(string semantic, out VertexElement element)
    {
        foreach (var candidate in Elements)
        {
            if (candidate.Semantic != semantic) continue;
            element = candidate;
            return true;
        }

        element = default;
        return false;
    }

    public static u32 SizeOf(VertexElementFormat format) => format switch
    {
        VertexElementFormat.Uint8 or VertexElementFormat.Sint8 or VertexElementFormat.Unorm8
            or VertexElementFormat.Snorm8 => 1,
        VertexElementFormat.Uint8x2 or VertexElementFormat.Sint8x2 or VertexElementFormat.Unorm8x2
            or VertexElementFormat.Snorm8x2 or VertexElementFormat.Uint16 or VertexElementFormat.Sint16
            or VertexElementFormat.Unorm16 or VertexElementFormat.Snorm16 or VertexElementFormat.Float16 => 2,
        VertexElementFormat.Uint8x4 or VertexElementFormat.Sint8x4 or VertexElementFormat.Unorm8x4
            or VertexElementFormat.Snorm8x4 or VertexElementFormat.Uint16x2 or VertexElementFormat.Sint16x2
            or VertexElementFormat.Unorm16x2 or VertexElementFormat.Snorm16x2 or VertexElementFormat.Float16x2
            or VertexElementFormat.Float32 or VertexElementFormat.Uint32 or VertexElementFormat.Sint32
            or VertexElementFormat.Unorm10_10_10_2 or VertexElementFormat.Snorm10_10_10_2
            or VertexElementFormat.Unorm8x4BGRA => 4,
        VertexElementFormat.Uint16x4 or VertexElementFormat.Sint16x4 or VertexElementFormat.Unorm16x4
            or VertexElementFormat.Snorm16x4 or VertexElementFormat.Float16x4 or VertexElementFormat.Float32x2
            or VertexElementFormat.Uint32x2 or VertexElementFormat.Sint32x2 => 8,
        VertexElementFormat.Float32x3 or VertexElementFormat.Uint32x3 or VertexElementFormat.Sint32x3 => 12,
        VertexElementFormat.Float32x4 or VertexElementFormat.Uint32x4 or VertexElementFormat.Sint32x4 => 16,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    public override string ToString() => Canonical(Stride, Elements);

    private static string Canonical(u32 stride, IReadOnlyList<VertexElement> elements) =>
        $"stride={stride};" + string.Concat(elements.Select(e => $"{e.Semantic}:{e.Format}@{e.Offset};"));

    private static u64 ComputeHash(u32 stride, IReadOnlyList<VertexElement> elements)
    {
        Span<u8> digest = stackalloc u8[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(stride, elements)), digest);
        return BinaryPrimitives.ReadUInt64LittleEndian(digest);
    }
}
