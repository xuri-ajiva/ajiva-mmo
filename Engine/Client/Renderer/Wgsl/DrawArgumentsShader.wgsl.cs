using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Gives every bucket the run of the index buffer that the triangles listed since the last run of this shader need, as
/// the arguments of one indexed draw each, and sizes the dispatch of <see cref="MeshletIndexShader"/>.
/// </summary>
/// <remarks>A single thread: a view has few buckets, and each run starts where the one before ends.</remarks>
[GenerateShader]
[WgslImport(typeof(ViewUniforms))]
[WgslImport(typeof(U32Buffer))]
public partial class DrawArgumentsShader
{
    [Group(0), BindingMode(BindingType.Uniform)]
    private ViewUniforms ubView;

    [Group(0), BindingMode(BindingType.Storage)]
    private U32Buffer counts;

    [Group(0), BindingMode(BindingType.Storage)]
    private U32Buffer arguments;

    [ComputeShader]
    [WorkgroupSize(1)]
    public void main()
    {
        const u32 rowLength = 256u;
        const u32 firstBucketCount = 4u;
        const u32 firstDraw = 8u;
        const u32 drawArgumentCount = 5u;
        var firstMeshlet = counts.Items[2];
        var endMeshlet = min(counts.Items[1], ubView.MeshletCapacity);
        arguments.Items[0] = rowLength;
        arguments.Items[1] = (endMeshlet - firstMeshlet + rowLength - 1u) / rowLength;
        arguments.Items[2] = 1u;
        arguments.Items[3] = firstMeshlet;
        arguments.Items[4] = endMeshlet;

        var triangles = counts.Items[3];
        for (var bucket = 0u; bucket < ubView.BucketCount; bucket++)
        {
            var first = min(triangles, ubView.TriangleCapacity);
            triangles += counts.Items[firstBucketCount + bucket];
            counts.Items[firstBucketCount + bucket] = 0u;
            var draw = firstDraw + bucket * drawArgumentCount;
            arguments.Items[draw] = (min(triangles, ubView.TriangleCapacity) - first) * 3u;
            arguments.Items[draw + 1u] = 1u;
            arguments.Items[draw + 2u] = first * 3u;
            arguments.Items[draw + 3u] = 0u;
            arguments.Items[draw + 4u] = 0u;
        }

        arguments.Items[5] = triangles;
        counts.Items[2] = endMeshlet;
        counts.Items[3] = triangles;
    }
}
