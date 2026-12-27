using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Engine.Common.Core.Assets;
using GlmSharp;

namespace Engine.Client.Renderer.Resources;

/// <summary>
/// A vertex of an opaque mesh in <see cref="SceneBuffers.Vertices"/>. Shaders read it from storage as their
/// <c>Vertex</c> struct, 14 floats in this order, and the asset cooker writes meshes in <see cref="Layout"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct SceneVertex
{
    public vec3 Position;
    public vec2 Tex0Coord;
    public vec2 Tex1Coord;
    public vec3 Normal;
    /// <summary>W is the handedness: bitangent = cross(normal, tangent) * W.</summary>
    public vec4 Tangent;

    public static VertexLayout Layout { get; } = new((u32)Unsafe.SizeOf<SceneVertex>(),
    [
        Element(nameof(Position), VertexElementFormat.Float32x3),
        Element(nameof(Tex0Coord), VertexElementFormat.Float32x2),
        Element(nameof(Tex1Coord), VertexElementFormat.Float32x2),
        Element(nameof(Normal), VertexElementFormat.Float32x3),
        Element(nameof(Tangent), VertexElementFormat.Float32x4),
    ]);

    private static VertexElement Element(string field, VertexElementFormat format) =>
        new(field, format, (u32)Marshal.OffsetOf<SceneVertex>(field));
}
