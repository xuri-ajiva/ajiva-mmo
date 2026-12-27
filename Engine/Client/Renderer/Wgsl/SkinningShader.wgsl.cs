using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Linear-blend skins every active animated instance into its slice of <see cref="Engine.Client.Renderer.Resources.SceneBuffers.Vertices"/>
/// in one compute dispatch so shadows, probes, culling, and all render paths read deformed geometry automatically.
/// </summary>
[GenerateShader]
[WgslImport(typeof(MeshVertex))]
[WgslImport(typeof(VerticesBuffer))]
[WgslImport(typeof(SkinVertex))]
[WgslImport(typeof(SkinVerticesBuffer))]
[WgslImport(typeof(BoneMatrix))]
[WgslImport(typeof(BoneMatricesBuffer))]
[WgslImport(typeof(SkinJob))]
[WgslImport(typeof(SkinJobsBuffer))]
[WgslImport(typeof(SkinWorkgroup))]
[WgslImport(typeof(SkinWorkgroupsBuffer))]
[WgslImport(typeof(SkinDispatchParams))]
public partial class SkinningShader
{
    [Group(0), BindingMode(BindingType.Uniform)]
    private SkinDispatchParams ubParams;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private SkinVerticesBuffer skinVertices;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private BoneMatricesBuffer boneMatrices;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private SkinJobsBuffer jobs;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private SkinWorkgroupsBuffer workgroups;

    // Rest-pose source and animated destination live in disjoint ranges of SceneBuffers.Vertices.
    [Group(0), BindingMode(BindingType.Storage)]
    private VerticesBuffer vertices;

    [ComputeShader]
    [WorkgroupSize(64)]
    public void main([Builtin("workgroup_id")] uvec3 group, [Builtin("local_invocation_index")] u32 local)
    {
        const u32 rowLength = 256u;
        var wgIndex = group.y * rowLength + group.x;
        if (wgIndex < ubParams.Count)
        {
            var wg = workgroups.Items[wgIndex];
            var job = jobs.Items[wg.JobIndex];
            var v = wg.FirstVertex + local;
            if (v < job.VertexCount)
            {
                var rest = vertices.Items[job.SourceVertexOffset + v];
                var skin = skinVertices.Items[job.SkinVertexOffset + v];
                var w = skin.Weights;

                var b0 = boneMatrices.Items[job.BoneOffset + skin.Joints.x];
                var b1 = boneMatrices.Items[job.BoneOffset + skin.Joints.y];
                var b2 = boneMatrices.Items[job.BoneOffset + skin.Joints.z];
                var b3 = boneMatrices.Items[job.BoneOffset + skin.Joints.w];

                var c0 = b0.C0 * w.x + b1.C0 * w.y + b2.C0 * w.z + b3.C0 * w.w;
                var c1 = b0.C1 * w.x + b1.C1 * w.y + b2.C1 * w.z + b3.C1 * w.w;
                var c2 = b0.C2 * w.x + b1.C2 * w.y + b2.C2 * w.z + b3.C2 * w.w;
                var c3 = b0.C3 * w.x + b1.C3 * w.y + b2.C3 * w.z + b3.C3 * w.w;
                var m = new mat4(c0, c1, c2, c3);

                var pos = (m * vec4(rest.PositionX, rest.PositionY, rest.PositionZ, 1.0f)).xyz;

                var rawN = (m * vec4(rest.NormalX, rest.NormalY, rest.NormalZ, 0.0f)).xyz;
                var nLen = length(rawN);
                var n = vec3(0.0f, 1.0f, 0.0f);
                if (nLen > 1e-6f)
                {
                    n = rawN / nLen;
                }

                var rawT = (m * vec4(rest.TangentX, rest.TangentY, rest.TangentZ, 0.0f)).xyz;
                var orthoT = rawT - n * dot(n, rawT);
                var tLen = length(orthoT);
                var t = vec3(1.0f, 0.0f, 0.0f);
                if (tLen > 1e-6f)
                {
                    t = orthoT / tLen;
                }

                vertices.Items[job.DestVertexOffset + v] = new MeshVertex(
                    pos.x, pos.y, pos.z,
                    rest.Tex0CoordX, rest.Tex0CoordY,
                    rest.Tex1CoordX, rest.Tex1CoordY,
                    n.x, n.y, n.z,
                    t.x, t.y, t.z, rest.TangentW);
            }
        }
    }
}
