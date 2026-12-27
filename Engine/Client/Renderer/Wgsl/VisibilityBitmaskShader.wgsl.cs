using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Screen-space ambient occlusion and one bounce of indirect light with a visibility bitmask (Therrien, Levesque and
/// Gilet, "Screen Space Indirect Lighting with Visibility Bitmask", 2023). Runs at half resolution: each output texel
/// stands for the top-left pixel of a 2x2 block and holds the indirect light arriving there in rgb and the share of
/// the hemisphere that sees the sky in alpha.
/// </summary>
/// <remarks>
/// <para>
/// Each texel walks a few screen-space slices through its position. In each slice, the hemisphere around the normal is
/// split into 32 sectors, one bit each. Every depth sample along the slice is treated as a slab of
/// <c>thickness</c> metres behind the visible surface, and it occludes the sectors between its front and back. A
/// sample that occludes sectors no closer sample already took sends the light it had last frame through them. Sectors
/// are spaced so each covers the same share of cosine-weighted light, so bit counts are irradiance weights directly.
/// </para>
/// <para>
/// Slice angles and step offsets follow a 4x4 texel pattern; <see cref="IndirectDenoiseShader"/> averages 4x4 texels,
/// which see every angle of the pattern. Each frame shifts both, and <see cref="IndirectAccumulateShader"/> averages
/// the frames.
/// </para>
/// <para>
/// Samples lie further apart the further out they are, and a small bright spot between them would light some texels
/// far too much and others not at all. So each reads the average light of the area it stands for, from a
/// <see cref="Engine.Client.Renderer.Pipelines.ColorPyramid"/>.
/// </para>
/// </remarks>
[GenerateShader]
public partial class VisibilityBitmaskShader
{
    public partial struct BitmaskUniforms(
        // World to view, for the normals.
        mat4 view,
        mat4 inverseProjection,
        // This frame's view space to last frame's clip space, to find where a sample was lit last frame.
        mat4 viewToPreviousClip,
        // Full resolution, the size of the depth, normal and color inputs.
        vec2 viewportSize,
        // How far samples reach, in metres.
        f32 radius,
        // How deep every visible surface is assumed to be, in metres.
        f32 thickness,
        // Full-resolution pixels per metre at a view depth of 1 m.
        f32 projectionScale,
        f32 maxRadiusPixels,
        u32 sliceCount,
        u32 stepCount,
        // Previous frame's reversed-Z projection parameters: linearDepth = scale / (depth + offset).
        f32 previousDepthScale,
        f32 previousDepthOffset,
        u32 hasPreviousDepth,
        // Counts up, to search elsewhere each frame.
        u32 frame
    );

    public partial struct FullscreenVaryings(
        [Builtin("position")] vec4 position
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private BitmaskUniforms ub;

    [Group(0)] private readonly texture_depth_2d uDepth = null!;
    // World normal encoded as n * 0.5 + 0.5.
    [Group(0)] private readonly texture_2d<f32> uWorldNormal = null!;
    // Last frame's lit opaque scene, linear light, from half the size down.
    [Group(0)] private readonly texture_2d<f32> uPreviousColor = null!;
    [Group(0)] private readonly sampler uPreviousSampler = null!;
    // Last frame's full-resolution reversed-Z depth, for disocclusion testing reprojected samples.
    [Group(0)] private readonly texture_depth_2d uPreviousDepth = null!;

    [VertexShader]
    public FullscreenVaryings vs_main([Builtin("vertex_index")] u32 vertexIndex)
    {
        var uv = vec2f(f32((vertexIndex << 1) & 2u), f32(vertexIndex & 2u));
        return new FullscreenVaryings(vec4f(uv * 2.0f - 1.0f, 0.0f, 1.0f));
    }

    /// <param name="pixel">Full-resolution window coordinates, y down, pixel centres at .5.</param>
    private vec3 ViewPositionAt(vec2 pixel, f32 depth)
    {
        var uv = pixel / ub.ViewportSize;
        var position = ub.InverseProjection * vec4(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f, depth, 1.0f);
        return position.xyz / position.w;
    }

    /// <summary>
    /// Where a direction falls on the bitmask, 0 to 1. Angles in the slice are measured from V, positive towards the
    /// slice's + side; the sine of the angle from the normal spaces sectors by cosine weight, and directions below the
    /// surface clamp to its ends.
    /// </summary>
    private f32 SectorPosition(f32 angle, f32 normalAngle)
    {
        const f32 halfPi = 1.57079632679f;
        return (sin(clamp(angle - normalAngle, -halfPi, halfPi)) + 1.0f) * 0.5f;
    }

    /// <summary>The 4x4 Bayer matrix, 0 to 15: neighbouring texels get values far apart.</summary>
    private u32 Bayer4(uvec2 texel)
    {
        var z = texel.x ^ texel.y;
        return ((z & 1u) << 3) | ((texel.y & 1u) << 2) | (z & 2u) | ((texel.y & 2u) >> 1);
    }

    /// <summary>The level of the color whose texels are as large as the area a sample stands for.</summary>
    private f32 ColorLevel(f32 t, f32 sampleDistance, f32 radiusPixels)
    {
        const f32 pi = 3.14159265359f;
        // Levels finer than that: the denoiser averages 16 texels with samples in between, over many frames.
        const f32 sharpness = 2.0f;
        // To the next sample along the slice, and to the next slice.
        var along = 2.0f * t * radiusPixels / f32(ub.StepCount);
        var across = sampleDistance * pi / f32(ub.SliceCount);
        // Level 0 has texels of two pixels.
        return 0.5f * log2(max(along * across, 1.0f)) - 1.0f - sharpness;
    }

    [FragmentShader]
    public vec4 fs_main(FullscreenVaryings v)
    {
        const f32 pi = 3.14159265359f;
        const f32 sectorCount = 32.0f;
        var texel = vec2i(floor(v.Position.xy));
        var coord = texel * 2;
        var depth = textureLoad(uDepth, coord, 0);
        if (depth <= 0.0f)
        {
            return vec4(0.0f, 0.0f, 0.0f, 1.0f);
        }

        var pixel = vec2f(f32(coord.x), f32(coord.y)) + 0.5f;
        var P = ViewPositionAt(pixel, depth);
        var V = normalize(-P);
        var worldNormal = textureLoad(uWorldNormal, coord, 0).xyz * 2.0f - 1.0f;
        var N = normalize((ub.View * vec4(worldNormal, 0.0f)).xyz);
        // Lift the origin off its own surface, so samples on the same plane don't round into a sector.
        var origin = P + N * (0.002f * abs(P.z));

        var radiusPixels = min(ub.Radius * ub.ProjectionScale / abs(P.z), ub.MaxRadiusPixels);
        if (radiusPixels < 2.0f)
        {
            return vec4(0.0f, 0.0f, 0.0f, 1.0f);
        }

        var pattern = Bayer4(vec2u(texel) & vec2u(3u));
        // Steps of the golden ratio's two-dimensional kin fill the range evenly, however many frames there are.
        var shift = vec2(0.7548777f, 0.5698403f) * f32(ub.Frame);
        var sliceJitter = fract((f32(pattern) + 0.5f) / 16.0f + shift.x);
        var stepJitter = fract((f32((pattern * 7u) & 15u) + 0.5f) / 16.0f + shift.y);

        var visibility = 0.0f;
        var indirect = vec3(0.0f);
        var totalWeight = 0.0f;
        for (var s = 0u; s < ub.SliceCount; s++)
        {
            var phi = (f32(s) + sliceJitter) / f32(ub.SliceCount) * pi;
            var direction = vec2(cos(phi), sin(phi));

            // The slice plane holds V and the view-space direction of one pixel along the slice at the same depth.
            var along = ViewPositionAt(pixel + direction, depth) - P;
            var ortho = normalize(along - dot(along, V) * V);
            var axis = cross(ortho, V);
            var projectedNormal = N - axis * dot(N, axis);
            var weight = length(projectedNormal);
            if (weight < 1e-4f)
            {
                continue;
            }

            var normalAngle = atan2(dot(projectedNormal, ortho), dot(projectedNormal, V));

            var occluded = 0u;
            var sliceLight = vec3(0.0f);
            for (var side = 0u; side < 2u; side++)
            {
                var sideSign = f32(side) * 2.0f - 1.0f;
                for (var j = 0u; j < ub.StepCount; j++)
                {
                    var t = (f32(j) + stepJitter) / f32(ub.StepCount);
                    var sampleDistance = max(t * t * radiusPixels, 2.0f);
                    var samplePixel = pixel + direction * (sideSign * sampleDistance);
                    if (samplePixel.x < 0.0f || samplePixel.y < 0.0f || samplePixel.x >= ub.ViewportSize.x ||
                        samplePixel.y >= ub.ViewportSize.y)
                    {
                        continue;
                    }

                    var sampleCoord = vec2i(floor(samplePixel));
                    var sampleDepth = textureLoad(uDepth, sampleCoord, 0);
                    if (sampleDepth <= 0.0f)
                    {
                        continue;
                    }

                    var S = ViewPositionAt(vec2f(f32(sampleCoord.x), f32(sampleCoord.y)) + 0.5f, sampleDepth);
                    var front = normalize(S - origin);
                    var back = normalize(S + normalize(S) * ub.Thickness - origin);
                    var frontAngle = sideSign * acos(clamp(dot(front, V), -1.0f, 1.0f));
                    var backAngle = sideSign * acos(clamp(dot(back, V), -1.0f, 1.0f));
                    var low = SectorPosition(min(frontAngle, backAngle), normalAngle);
                    var high = SectorPosition(max(frontAngle, backAngle), normalAngle);

                    var first = min(u32(low * sectorCount), 31u);
                    var count = min(u32(ceil((high - low) * sectorCount)), 32u - first);
                    var sampleBits = insertBits(0u, 0xFFFFFFFFu, first, count);
                    var newBits = sampleBits & ~occluded;
                    if (newBits != 0u && ub.HasPreviousDepth != 0u)
                    {
                        var previousClip = ub.ViewToPreviousClip * vec4(S, 1.0f);
                        if (previousClip.w > 0.0f)
                        {
                            var previousUv = previousClip.xy / previousClip.w * vec2(0.5f, -0.5f) + 0.5f;
                            if (previousUv.x >= 0.0f && previousUv.y >= 0.0f && previousUv.x < 1.0f &&
                                previousUv.y < 1.0f)
                            {
                                var prevCoord = clamp(vec2i(floor(previousUv * ub.ViewportSize)), vec2i(0),
                                    vec2i(ub.ViewportSize) - vec2i(1));
                                var prevDepth = textureLoad(uPreviousDepth, prevCoord, 0);
                                if (prevDepth > 0.0f)
                                {
                                    var prevLinearDepth = ub.PreviousDepthScale / (prevDepth + ub.PreviousDepthOffset);
                                    var tolerance = max(0.05f * previousClip.w, 0.05f);
                                    if (abs(prevLinearDepth - previousClip.w) <= tolerance)
                                    {
                                        var light = textureSampleLevel(uPreviousColor, uPreviousSampler, previousUv,
                                            ColorLevel(t, sampleDistance, radiusPixels)).rgb;
                                        var sampleNormal = textureLoad(uWorldNormal, sampleCoord, 0).xyz * 2.0f - 1.0f;
                                        var sampleN = (ub.View * vec4(sampleNormal, 0.0f)).xyz;
                                        // A surface lights the origin only from its front.
                                        var emitted = clamp(dot(sampleN, -front), 0.0f, 1.0f);
                                        // Fades out towards the radius, or a bright spot would light a disc with a hard edge.
                                        var reach = clamp(distance(S, origin) / ub.Radius, 0.0f, 1.0f);
                                        var fade = 1.0f - reach * reach;
                                        sliceLight += light * (emitted * fade * f32(countOneBits(newBits)) / sectorCount);
                                    }
                                }
                            }
                        }
                    }

                    occluded = occluded | sampleBits;
                }
            }

            visibility += weight * (1.0f - f32(countOneBits(occluded)) / sectorCount);
            indirect += weight * sliceLight;
            totalWeight += weight;
        }

        if (totalWeight <= 0.0f)
        {
            return vec4(0.0f, 0.0f, 0.0f, 1.0f);
        }

        return vec4(indirect / totalWeight, visibility / totalWeight);
    }
}
