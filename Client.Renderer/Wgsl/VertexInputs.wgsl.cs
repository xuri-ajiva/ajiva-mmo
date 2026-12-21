using System.Numerics;
using Generators;
using GlmSharp;

namespace Client.Wgsl;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming

/// <summary>Per-vertex input for gizmo meshes.</summary>
[GenerateWgsl, VertexInput]
public partial struct GizmoVertex(
    vec3 position,
    vec2 tex0Coord
);

/// <summary>One end of a debug line.</summary>
[GenerateWgsl, VertexInput]
public partial struct LineVertex(
    vec3 position,
    vec4 color
);

/// <summary>Per-vertex input for ImGui draw lists.</summary>
[GenerateWgsl, VertexInput]
public partial struct ImGuiVertex(
    vec2 position,
    vec2 uv,
    [VertexFormat(VertexInputFormat.Unorm8x4)] vec4 color
);

/// <summary>Per-vertex input for RmlUi draw lists.</summary>
[GenerateWgsl, VertexInput]
public partial struct RmlVertex(
    vec2 position,
    [VertexFormat(VertexInputFormat.Unorm8x4)] vec4 color,
    vec2 tex0Coord
);

/// <summary>Per-vertex input for legacy temple meshes.</summary>
[GenerateWgsl, VertexInput]
public partial struct TempleVertex(
    vec3 position,
    vec2 tex0Coord,
    vec2 tex1Coord,
    vec3 normal,
    vec3 tangent
);

/// <summary>
/// Per-instance transform and highlight color bound in vertex slot 1. Starts at location 5 so it does not collide
/// with any vertex input struct bound in slot 0.
/// </summary>
[GenerateWgsl, VertexInput]
public partial struct TransformInstance(
    [Location(5)] vec4 transform0,
    vec4 transform1,
    vec4 transform2,
    vec4 transform3,
    vec4 highlightColor
)
{
    public void SetTransform(Matrix4x4 transform)
    {
        Transform0 = new vec4(transform.M11, transform.M12, transform.M13, transform.M14);
        Transform1 = new vec4(transform.M21, transform.M22, transform.M23, transform.M24);
        Transform2 = new vec4(transform.M31, transform.M32, transform.M33, transform.M34);
        Transform3 = new vec4(transform.M41, transform.M42, transform.M43, transform.M44);
    }
}
