using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Third step of drawing a view's meshlets: gives every bucket the run of the index buffer its triangles need, as the
/// arguments of one indexed draw each, and sizes the dispatch of <see cref="MeshletIndexShader"/>.
/// </summary>
/// <remarks>A single thread: a view has few buckets, and each run starts where the one before ends.</remarks>
[GenerateShader]
public partial class DrawArgumentsShader
{
    /// <summary>The layout of <see cref="InstanceCullShader.ViewUniforms"/>, whose buffer is bound here.</summary>
    public partial struct ViewUniforms(
        // World-space planes with unit normals; a point p is inside where dot(plane, (p, 1)) >= 0.
        vec4 plane0,
        vec4 plane1,
        vec4 plane2,
        vec4 plane3,
        vec4 plane4,
        vec4 plane5,
        // w 1: the eye's position. w 0: an orthographic view's direction.
        vec4 eye,
        u32 batchCount,
        u32 bucketCount,
        u32 chunkCapacity,
        u32 meshletCapacity,
        u32 triangleCapacity,
        u32 padding0,
        u32 padding1,
        u32 padding2
    );

    /// <summary>See <see cref="InstanceCullShader.Counts"/>.</summary>
    public partial struct Counts(
        u32[] items
    );

    /// <summary>
    /// Three dispatch arguments, the meshlets in view, the triangles in view, then five indexed draw arguments per
    /// bucket. Triangles in view may exceed what was drawn when the buffers are too small.
    /// </summary>
    public partial struct Arguments(
        u32[] items
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private ViewUniforms ubView;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private Counts counts;

    [Group(0), BindingMode(BindingType.Storage)]
    private Arguments arguments;

    [ComputeShader]
    [WorkgroupSize(1)]
    public void main()
    {
        const u32 rowLength = 256u;
        const u32 firstBucketCount = 4u;
        const u32 drawArgumentCount = 5u;
        var meshlets = counts.Items[1];
        arguments.Items[0] = rowLength;
        arguments.Items[1] = (min(meshlets, ubView.MeshletCapacity) + rowLength - 1u) / rowLength;
        arguments.Items[2] = 1u;
        arguments.Items[3] = meshlets;

        var triangles = 0u;
        for (var bucket = 0u; bucket < ubView.BucketCount; bucket++)
        {
            var first = min(triangles, ubView.TriangleCapacity);
            triangles += counts.Items[firstBucketCount + bucket];
            var draw = (bucket + 1u) * drawArgumentCount;
            arguments.Items[draw] = (min(triangles, ubView.TriangleCapacity) - first) * 3u;
            arguments.Items[draw + 1u] = 1u;
            arguments.Items[draw + 2u] = first * 3u;
            arguments.Items[draw + 3u] = 0u;
            arguments.Items[draw + 4u] = 0u;
        }

        arguments.Items[4] = triangles;
    }
}
