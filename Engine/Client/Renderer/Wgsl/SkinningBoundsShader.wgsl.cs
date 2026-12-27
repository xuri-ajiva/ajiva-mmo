using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Recomputes each skinned meshlet's bounding sphere from its freshly skinned vertices and disables its normal cone
/// so frustum and occlusion culling remain exact under arbitrary bone deformation.
/// </summary>
[GenerateShader]
[WgslImport(typeof(MeshVertex))]
[WgslImport(typeof(VerticesBuffer))]
[WgslImport(typeof(Meshlet))]
[WgslImport(typeof(MeshletsBuffer))]
[WgslImport(typeof(MeshletDataBuffer))]
[WgslImport(typeof(SkinDispatchParams))]
public partial class SkinningBoundsShader
{
    [Group(0), BindingMode(BindingType.Uniform)]
    private SkinDispatchParams ubParams;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private MeshletDataBuffer skinnedMeshletIndices;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private MeshletDataBuffer meshletData;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private VerticesBuffer vertices;

    [Group(0), BindingMode(BindingType.Storage)]
    private MeshletsBuffer meshlets;

    [ComputeShader]
    [WorkgroupSize(64)]
    public void main([Builtin("workgroup_id")] uvec3 group, [Builtin("local_invocation_index")] u32 local)
    {
        const u32 rowLength = 256u;
        var index = (group.y * rowLength + group.x) * 64u + local;
        if (index < ubParams.Count)
        {
            var meshletIndex = skinnedMeshletIndices.Items[index];
            var meshlet = meshlets.Items[meshletIndex];
            var triCount = meshlet.TriangleCount;
            if (triCount > 0u)
            {
                var minPos = vec3(1e30f);
                var maxPos = vec3(-1e30f);

                for (var t = 0u; t < triCount; t++)
                {
                    var packed = meshletData.Items[meshlet.FirstTriangle + t];
                    var i0 = packed & 255u;
                    var i1 = (packed >> 8) & 255u;
                    var i2 = (packed >> 16) & 255u;

                    var v0 = vertices.Items[meshletData.Items[meshlet.FirstVertex + i0]];
                    var v1 = vertices.Items[meshletData.Items[meshlet.FirstVertex + i1]];
                    var v2 = vertices.Items[meshletData.Items[meshlet.FirstVertex + i2]];

                    var p0 = vec3(v0.PositionX, v0.PositionY, v0.PositionZ);
                    var p1 = vec3(v1.PositionX, v1.PositionY, v1.PositionZ);
                    var p2 = vec3(v2.PositionX, v2.PositionY, v2.PositionZ);

                    minPos = min(minPos, min(p0, min(p1, p2)));
                    maxPos = max(maxPos, max(p0, max(p1, p2)));
                }

                var center = (minPos + maxPos) * 0.5f;
                var radiusSq = 0.0f;
                for (var t = 0u; t < triCount; t++)
                {
                    var packed = meshletData.Items[meshlet.FirstTriangle + t];
                    var i0 = packed & 255u;
                    var i1 = (packed >> 8) & 255u;
                    var i2 = (packed >> 16) & 255u;

                    var v0 = vertices.Items[meshletData.Items[meshlet.FirstVertex + i0]];
                    var v1 = vertices.Items[meshletData.Items[meshlet.FirstVertex + i1]];
                    var v2 = vertices.Items[meshletData.Items[meshlet.FirstVertex + i2]];

                    var d0 = vec3(v0.PositionX, v0.PositionY, v0.PositionZ) - center;
                    var d1 = vec3(v1.PositionX, v1.PositionY, v1.PositionZ) - center;
                    var d2 = vec3(v2.PositionX, v2.PositionY, v2.PositionZ) - center;

                    radiusSq = max(radiusSq, max(dot(d0, d0), max(dot(d1, d1), dot(d2, d2))));
                }

                meshlets.Items[meshletIndex].Center = center;
                meshlets.Items[meshletIndex].Radius = sqrt(radiusSq);
                // Deforming surfaces can turn normals arbitrarily; disable backface cone culling on skinned meshlets.
                meshlets.Items[meshletIndex].ConeCutoff = 2.0f;
            }
        }
    }
}
