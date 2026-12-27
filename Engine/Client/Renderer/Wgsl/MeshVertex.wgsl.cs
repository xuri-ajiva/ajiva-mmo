using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming

/// <summary>The layout of <see cref="Engine.Client.Renderer.Resources.SceneVertex"/>; floats, because WGSL aligns vectors.</summary>
[GenerateWgsl]
public partial struct MeshVertex(
    f32 positionX,
    f32 positionY,
    f32 positionZ,
    f32 tex0CoordX,
    f32 tex0CoordY,
    f32 tex1CoordX,
    f32 tex1CoordY,
    f32 normalX,
    f32 normalY,
    f32 normalZ,
    f32 tangentX,
    f32 tangentY,
    f32 tangentZ,
    f32 tangentW
);

[GenerateWgsl]
public partial struct VerticesBuffer(
    MeshVertex[] items
);

/// <summary>
/// The floats of <see cref="Engine.Client.Renderer.Resources.SceneVertex"/> in pairs, seven per vertex. A pixel reads three
/// vertices, and pairs take half the loads of single floats: position and the first texture coordinate in
/// [0] to [2].x, the second in [2].y and [3].x, the normal in [3].y and [4], the tangent in [5] and [6].
/// </summary>
[GenerateWgsl]
public partial struct VertexPairsBuffer(
    vec2[] items
);
