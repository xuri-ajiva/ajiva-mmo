using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Second step of shading the visibility buffer: gives every bucket a run of the work list, as the arguments of a draw of
/// two triangles per entry, and sizes the dispatch of <see cref="SurfaceSortShader"/>.
/// </summary>
[GenerateShader]
public partial class SurfaceArgumentsShader
{
    public partial struct TileUniforms(
        uvec2 tileCounts,
        u32 bucketCount,
        // u32s of one tile's bucket set.
        u32 setLength
    );

    /// <summary>See <see cref="SurfaceClassifyShader.WorkTotals"/>.</summary>
    public partial struct WorkTotals(
        u32[] items
    );

    /// <summary>Three dispatch arguments, an unused u32, then four draw arguments per bucket.</summary>
    public partial struct Arguments(
        u32[] items
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private TileUniforms ub;

    [Group(0), BindingMode(BindingType.Storage)]
    private WorkTotals totals;

    [Group(0), BindingMode(BindingType.Storage)]
    private Arguments arguments;

    [ComputeShader]
    [WorkgroupSize(1)]
    public void main()
    {
        var first = 0u;
        for (var bucket = 0u; bucket < ub.BucketCount; bucket++)
        {
            var count = totals.Items[bucket + 1u];
            var draw = (bucket + 1u) * 4u;
            arguments.Items[draw] = count * 6u;
            arguments.Items[draw + 1u] = 1u;
            arguments.Items[draw + 2u] = first * 6u;
            arguments.Items[draw + 3u] = 0u;
            // From here on, where the bucket's next entry goes.
            totals.Items[bucket + 1u] = first;
            first += count;
        }

        // From here on, how much is listed: more may have been found than fits.
        totals.Items[0] = first;
        arguments.Items[0] = (first + 255u) / 256u;
        arguments.Items[1] = 1u;
        arguments.Items[2] = 1u;
    }
}
