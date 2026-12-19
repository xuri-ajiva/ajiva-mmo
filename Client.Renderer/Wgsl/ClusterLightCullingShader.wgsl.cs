using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Sorts the lights into view-space clusters for <see cref="PbrForwardShader"/>: one thread per cluster tests every
/// light against the cluster's box and sets a bit for each one that reaches it. A bit per light can't overflow, however
/// many lights crowd into a cluster, and as each cluster has words of its own, threads need no atomics.
/// </summary>
/// <remarks>
/// A cluster's run starts with one bit per word that isn't 0, so readers skip the empty ones, 1024 lights at a time.
/// With <c>words = ceil(lightCount / 32)</c> and <c>groups = ceil(words / 32)</c> the run is <c>groups + words</c> long
/// (<see cref="Client.Renderer.Pipelines.ForwardPlusPipeline.ClusterStride"/>).
/// <para>
/// Clusters split the screen into <c>clusterCounts.xy</c> tiles and the view depth into <c>clusterCounts.z</c>
/// slices that grow exponentially from <c>sliceNear</c> to <c>sliceFar</c>. The first slice starts at the camera and
/// the last reaches infinity, so every visible point falls into a cluster.
/// </para>
/// </remarks>
[GenerateShader]
public partial class ClusterLightCullingShader
{
    public partial struct CullUniforms(
        mat4 view,
        uvec3 clusterCounts,
        u32 lightCount,
        // Projection scale: x_ndc = projectionScale.x * x_view / -z_view, the same for y.
        vec2 projectionScale,
        f32 sliceNear,
        f32 sliceFar
    );

    /// <summary>The layout of <see cref="PbrDeferredLightingShader.LightData"/>, whose buffer is bound here.</summary>
    public partial struct LightData(
        vec3 position,
        // 0 = directional (position holds the direction), 1 = point
        u32 type,
        vec3 color,
        f32 radius,
        // Where the light was when its shadow map was drawn, and how far the map reaches.
        vec3 shadowOrigin,
        f32 shadowReach,
        // 1 to 3 for the cube arrays of LightShadowPipeline, 0 for none.
        u32 shadowMap,
        u32 shadowIndex,
        f32 shadowStrength,
        // How wide a texel of the map is at 1 metre.
        f32 shadowTexel
    );

    public partial struct LightsBuffer(
        LightData[] lights
    );

    public partial struct ClusterLights(
        u32[] entries
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private CullUniforms ubCull;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private LightsBuffer lightsBuffer;

    [Group(0), BindingMode(BindingType.Storage)]
    private ClusterLights clusterLights;

    private f32 SliceDepth(u32 slice)
    {
        var t = f32(slice) / f32(ubCull.ClusterCounts.z);
        return ubCull.SliceNear * pow(ubCull.SliceFar / ubCull.SliceNear, t);
    }

    [ComputeShader]
    [WorkgroupSize(64)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        var counts = ubCull.ClusterCounts;
        var cluster = id.x;
        if (cluster < counts.x * counts.y * counts.z)
        {
            var tileX = cluster % counts.x;
            var tileY = cluster / counts.x % counts.y;
            var slice = cluster / (counts.x * counts.y);

            // The tile's NDC rectangle, y up.
            var ndcMin = vec2(f32(tileX), f32(tileY)) / vec2(f32(counts.x), f32(counts.y)) * 2.0f - 1.0f;
            var ndcMax = vec2(f32(tileX + 1u), f32(tileY + 1u)) / vec2(f32(counts.x), f32(counts.y)) * 2.0f - 1.0f;

            // View depth (distance along -z) of the slice.
            var near = select(SliceDepth(slice), 0.0f, slice == 0u);
            var far = select(SliceDepth(slice + 1u), 1.0e30f, slice + 1u == counts.z);

            // The box around the frustum piece: x and y grow with depth, so the extremes sit on the near or far plane.
            var xs = vec4(ndcMin.x * near, ndcMax.x * near, ndcMin.x * far, ndcMax.x * far) / ubCull.ProjectionScale.x;
            var ys = vec4(ndcMin.y * near, ndcMax.y * near, ndcMin.y * far, ndcMax.y * far) / ubCull.ProjectionScale.y;
            var boxMin = vec3(min(min(xs.x, xs.y), min(xs.z, xs.w)), min(min(ys.x, ys.y), min(ys.z, ys.w)), -far);
            var boxMax = vec3(max(max(xs.x, xs.y), max(xs.z, xs.w)), max(max(ys.x, ys.y), max(ys.z, ys.w)), -near);

            var wordCount = (ubCull.LightCount + 31u) / 32u;
            var groupCount = (wordCount + 31u) / 32u;
            var start = cluster * (groupCount + wordCount);
            var bits = 0u;
            var words = 0u;
            for (var i = 0u; i < ubCull.LightCount; i++)
            {
                var light = lightsBuffer.Lights[i];
                var reaches = true;
                if (light.Type != 0u)
                {
                    var center = (ubCull.View * vec4(light.Position, 1.0f)).xyz;
                    var closest = clamp(center, boxMin, boxMax);
                    var offset = center - closest;
                    reaches = dot(offset, offset) <= light.Radius * light.Radius;
                }

                if (reaches)
                {
                    bits = bits | (1u << (i32)(i & 31u));
                }

                var last = i + 1u == ubCull.LightCount;
                if ((i & 31u) == 31u || last)
                {
                    var word = i >> 5;
                    clusterLights.Entries[start + groupCount + word] = bits;
                    words = words | (select(0u, 1u, bits != 0u) << (i32)(word & 31u));
                    bits = 0u;
                    if ((word & 31u) == 31u || last)
                    {
                        clusterLights.Entries[start + (word >> 5)] = words;
                        words = 0u;
                    }
                }
            }
        }
    }
}
