using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Last step before drawing a view's meshlets: writes the triangles of each one listed since the last time into its
/// bucket's run of the index buffer, one workgroup per meshlet and one thread per triangle.
/// </summary>
/// <remarks>
/// An index holds the meshlet's place in the visible list in its upper 24 bits and the vertex's place in the meshlet in
/// the lower 8, so vertex shaders find instance and vertex from it, and corners that share a vertex share its result.
/// </remarks>
[GenerateShader]
public partial class MeshletIndexShader
{
    /// <summary>A meshlet in view. Its place in the list is the upper 24 bits of the indices that draw it.</summary>
    public partial struct VisibleMeshlet(
        u32 instance,
        u32 firstVertex,
        u32 firstTriangle,
        u32 triangleCount,
        u32 bucket,
        // Where its triangles start among its bucket's.
        u32 triangleInBucket
    );

    public partial struct VisibleMeshletsBuffer(
        VisibleMeshlet[] items
    );

    /// <summary>See <see cref="Client.Renderer.Resources.SceneBuffers.MeshletData"/>.</summary>
    public partial struct MeshletDataBuffer(
        u32[] items
    );

    /// <summary>See <see cref="DrawArgumentsShader.Arguments"/>.</summary>
    public partial struct Arguments(
        u32[] items
    );

    public partial struct IndicesBuffer(
        u32[] items
    );

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private VisibleMeshletsBuffer visibleMeshlets;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private MeshletDataBuffer meshletData;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private Arguments arguments;

    [Group(0), BindingMode(BindingType.Storage)]
    private IndicesBuffer indices;

    [ComputeShader]
    [WorkgroupSize(128)]
    public void main([Builtin("workgroup_id")] uvec3 group, [Builtin("local_invocation_index")] u32 local)
    {
        const u32 rowLength = 256u;
        const u32 firstDraw = 8u;
        const u32 drawArgumentCount = 5u;
        var slot = arguments.Items[3] + group.y * rowLength + group.x;
        if (slot < arguments.Items[4])
        {
            var meshlet = visibleMeshlets.Items[slot];
            if (local < meshlet.TriangleCount)
            {
                var draw = firstDraw + meshlet.Bucket * drawArgumentCount;
                var offset = (meshlet.TriangleInBucket + local) * 3u;
                if (offset < arguments.Items[draw])
                {
                    var triangle = meshletData.Items[meshlet.FirstTriangle + local];
                    var output = arguments.Items[draw + 2u] + offset;
                    indices.Items[output] = (slot << 8) | (triangle & 255u);
                    indices.Items[output + 1u] = (slot << 8) | ((triangle >> 8) & 255u);
                    indices.Items[output + 2u] = (slot << 8) | ((triangle >> 16) & 255u);
                }
            }
        }
    }
}
