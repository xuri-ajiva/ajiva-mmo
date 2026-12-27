using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Follows one ray per pixel through the depth buffer, in a random direction among those the surface mirrors to the
/// camera, and takes the light of what it meets from the last frame. <see cref="ReflectionAccumulateShader"/> averages the
/// rays of neighbours and of many frames.
/// </summary>
/// <remarks>
/// Rays cross the screen in steps as large as <see cref="NearestDepthShader"/>'s pyramid shows to be empty (Uludag,
/// "Hi-Z Screen-Space Cone-Traced Reflections"), so thin things are met however far away they are.
/// </remarks>
[GenerateShader]
[WgslImport(typeof(FogUniforms))]
[WgslImport(typeof(SkyDiffuseUniforms))]
[WgslImport(typeof(FogCommon))]
public partial class ReflectionTraceShader
{
    public partial struct TraceUniforms(
        mat4 view,
        mat4 inverseView,
        mat4 projection,
        mat4 inverseProjection,
        // This frame's view space to last frame's clip space.
        mat4 viewToPreviousClip,
        vec2 viewportSize,
        // Reversed-Z projection parameters: linearDepth = scale / (depth + offset).
        f32 depthScale,
        f32 depthOffset,
        f32 maxRoughness,
        f32 thickness,
        u32 maxSteps,
        // Shifts the random directions, so frames find different samples.
        u32 frame,
        // Number of levels of the depth pyramid.
        u32 levels,
        f32 padding0,
        f32 padding1,
        f32 padding2
    );

    public partial struct FullscreenVaryings(
        [Builtin("position")] vec4 position
    );

    public partial struct TraceTargets(
        // The light found, times how much of it counts, which is in alpha: 0 where a ray met nothing.
        vec4 light,
        // How far the ray went, in metres.
        f32 distance
    );

    /// <summary>Where a ray met something, in pixels and depth; z is 0 when it met nothing.</summary>
    public partial struct RayHit(
        vec3 position
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private TraceUniforms ub;

    [Group(0), BindingMode(BindingType.Uniform)]
    private FogUniforms ubFog;

    [Group(0), BindingMode(BindingType.Uniform)]
    private SkyDiffuseUniforms ubSky;

    [Group(0)] private readonly texture_depth_2d uDepth = null!;
    // The first level has half the size of the depth buffer.
    [Group(0)] private readonly texture_2d<f32> uNearestDepth = null!;
    [Group(0)] private readonly texture_2d<f32> uWorldNormal = null!;
    // Roughness in g.
    [Group(0)] private readonly texture_2d<f32> uSurface = null!;
    // The last frame's lit color, without fog; how much of the pixel it covers in alpha.
    [Group(0)] private readonly texture_2d<f32> uPreviousColor = null!;

    [Group(0), BindingMode(BindingType.Filtering)]
    private readonly sampler uSampler = null!;

    // The last frame's view depths in g; see ReflectionAccumulateShader.
    [Group(0)] private readonly texture_2d<f32> uPreviousDistance = null!;

    [VertexShader]
    public FullscreenVaryings vs_main([Builtin("vertex_index")] u32 vertexIndex)
    {
        var uv = vec2f(f32((vertexIndex << 1) & 2u), f32(vertexIndex & 2u));
        return new FullscreenVaryings(vec4f(uv * 2.0f - 1.0f, 0.0f, 1.0f));
    }

    private vec3 ViewPositionAt(vec2 pixel, f32 depth)
    {
        var uv = pixel / ub.ViewportSize;
        var position = ub.InverseProjection * vec4(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f, depth, 1.0f);
        return position.xyz / position.w;
    }

    /// <summary>The pixel and depth a point in view space shows at.</summary>
    private vec3 ScreenPositionOf(vec3 position)
    {
        var clip = ub.Projection * vec4(position, 1.0f);
        var ndc = clip.xyz / clip.w;
        return vec3((ndc.xy * vec2(0.5f, -0.5f) + 0.5f) * ub.ViewportSize, ndc.z);
    }

    private f32 DistanceOf(f32 depth)
    {
        return ub.DepthScale / max(depth + ub.DepthOffset, 1e-9f);
    }

    /// <summary>Two random numbers for a pixel: spread evenly over the frames, and unlike the neighbours'.</summary>
    private vec2 RandomOf(uvec2 pixel)
    {
        // Jarzynski and Olano, "Hash Functions for GPU Rendering" (pcg2d).
        var x = pixel.x * 1664525u + 1013904223u;
        var y = pixel.y * 1664525u + 1013904223u;
        for (var i = 0u; i < 2u; i++)
        {
            x = x + y * 1664525u;
            y = y + x * 1664525u;
            x = x ^ (x >> 16);
            y = y ^ (y >> 16);
        }

        var start = vec2(f32(x & 65535u), f32(y & 65535u)) / 65536.0f;
        // Steps of the golden ratio's two-dimensional kin fill the square evenly, however many frames there are.
        return fract(start + vec2(0.7548777f, 0.5698403f) * f32(ub.Frame));
    }

    /// <summary>
    /// A normal among those of the microscopic facets that face the viewer (Heitz, "Sampling the GGX Distribution of
    /// Visible Normals"), so nearly every ray counts the same.
    /// </summary>
    /// <param name="toViewer">In a space where the surface's normal is z.</param>
    private vec3 FacetNormal(vec3 toViewer, f32 alpha, vec2 random)
    {
        var stretched = normalize(vec3(toViewer.xy * alpha, toViewer.z));
        var lengthSqr = dot(stretched.xy, stretched.xy);
        var side = vec3(1.0f, 0.0f, 0.0f);
        if (lengthSqr > 1e-7f)
        {
            side = vec3(-stretched.y, stretched.x, 0.0f) / sqrt(lengthSqr);
        }

        var other = cross(stretched, side);
        var radius = sqrt(random.x);
        var angle = 6.28318530718f * random.y;
        var x = radius * cos(angle);
        var share = 0.5f * (1.0f + stretched.z);
        var y = mix(sqrt(max(1.0f - x * x, 0.0f)), radius * sin(angle), share);
        var facet = side * x + other * y + stretched * sqrt(max(1.0f - x * x - y * y, 0.0f));
        return normalize(vec3(facet.xy * alpha, max(facet.z, 1e-4f)));
    }

    private f32 NearestDepthAt(ivec2 cell, u32 level)
    {
        if (level == 0u)
        {
            return textureLoad(uDepth, cell, 0);
        }

        var size = vec2i(textureDimensions(uNearestDepth, level - 1u));
        return textureLoad(uNearestDepth, min(cell, size - 1), i32(level) - 1).r;
    }

    /// <summary>
    /// How deep the thing at a pixel is assumed to be, in metres: a round one has nothing behind its outline, or rays that
    /// pass behind it would draw it out to a cylinder.
    /// </summary>
    private f32 DepthBehind(ivec2 pixel, f32 distance)
    {
        var focal = vec2(vec4(ub.Projection[0]).x, vec4(ub.Projection[1]).y);
        var ndc = (vec2f(pixel) + 0.5f) / ub.ViewportSize * vec2(2.0f, -2.0f) + vec2(-1.0f, 1.0f);
        var toViewer = -normalize(vec3(ndc / focal, -1.0f));
        var normal = textureLoad(uWorldNormal, pixel, 0).xyz * 2.0f - 1.0f;
        var facing = clamp(dot(normalize((ub.View * vec4(normal, 0.0f)).xyz), toViewer), 0.1f, 1.0f);
        // And how far a slanted surface goes back within a pixel, or rays slip through floors.
        var pixelSize = distance * 2.0f / (focal.y * ub.ViewportSize.y);
        return ub.Thickness * facing + pixelSize * sqrt(1.0f - facing * facing) / facing;
    }

    /// <summary>Follows a ray across the screen, from <paramref name="start"/> on by shares of <paramref name="way"/>.</summary>
    private RayHit Follow(vec3 start, vec3 way)
    {
        // Never quite parallel to a row or column, so the borders ahead stay finite.
        var across = select(way.xy, vec2(1e-6f), abs(way.xy) < vec2(1e-6f));
        var ahead = step(vec2(0.0f), across);
        var inverse = 1.0f / across;
        // Where the ray leaves the screen.
        var exits = (ahead * ub.ViewportSize - start.xy) * inverse;
        var last = min(min(exits.x, exits.y), 1.0f);
        // A little past a border, so the next cell is the one behind it.
        var nudge = 0.01f * sign(across);

        // Its own pixel can't be in the way.
        var borders = (floor(start.xy) + ahead + nudge - start.xy) * inverse;
        var at = min(borders.x, borders.y);
        var level = 0u;
        for (var i = 0u; i < ub.MaxSteps && at < last; i++)
        {
            var size = exp2(f32(level));
            var here = start + way * at;
            var cell = floor(here.xy / size);
            borders = ((cell + ahead) * size + nudge - start.xy) * inverse;
            var next = min(min(borders.x, borders.y), last);
            var nearest = NearestDepthAt(vec2i(cell), level);
            var depthThere = start.z + way.z * next;
            if (min(here.z, depthThere) > nearest)
            {
                // In front of everything in the cell.
                at = next;
                level = min(level + 1u, ub.Levels);
                continue;
            }

            if (level > 0u)
            {
                if (way.z < 0.0f && here.z > nearest)
                {
                    at = max(at, (nearest - start.z) / way.z);
                }

                level = level - 1u;
                continue;
            }

            // In or behind the pixel's surface; past its back the ray goes on.
            var surface = DistanceOf(nearest);
            if (nearest > 0.0f && DistanceOf(max(here.z, depthThere)) <= surface + DepthBehind(vec2i(cell), surface))
            {
                return new RayHit(vec3(floor(here.xy) + 0.5f, nearest));
            }

            at = next;
        }

        return new RayHit(vec3(0.0f));
    }

    /// <summary>1 where the last frame showed something about this far away, else 0.</summary>
    private f32 ShowedDistance(ivec2 pixel, f32 distance)
    {
        var at = clamp(pixel, vec2i(0), vec2i(ub.ViewportSize) - 1);
        return step(abs(textureLoad(uPreviousDistance, at, 0).g - distance), max(0.05f * distance, 0.1f));
    }

    [FragmentShader]
    public TraceTargets fs_main(FullscreenVaryings v)
    {
        const f32 furthest = 1000.0f;
        const f32 nearPlane = 0.02f;
        var nothing = new TraceTargets(vec4(0.0f), furthest);
        var pixel = vec2i(floor(v.Position.xy));
        var depth = textureLoad(uDepth, pixel, 0);
        var roughness = textureLoad(uSurface, pixel, 0).g;
        if (depth <= 0.0f || roughness >= ub.MaxRoughness)
        {
            return nothing;
        }

        var P = ViewPositionAt(v.Position.xy, depth);
        var V = normalize(-P);
        var worldNormal = textureLoad(uWorldNormal, pixel, 0).xyz * 2.0f - 1.0f;
        var N = normalize((ub.View * vec4(worldNormal, 0.0f)).xyz);

        // A space around the normal (Duff et al., "Building an Orthonormal Basis, Revisited").
        var turn = select(-1.0f, 1.0f, N.z >= 0.0f);
        var a = -1.0f / (turn + N.z);
        var b = N.x * N.y * a;
        var T = vec3(1.0f + turn * N.x * N.x * a, turn * b, -turn * N.x);
        var B = vec3(b, turn + N.y * N.y * a, -N.y);
        var facet = FacetNormal(vec3(dot(V, T), dot(V, B), max(dot(V, N), 1e-3f)), roughness * roughness,
            RandomOf(vec2u(pixel)));
        var direction = reflect(-V, normalize(T * facet.x + B * facet.y + N * facet.z));
        if (dot(direction, N) <= 0.0f)
        {
            return nothing;
        }

        // Lifted off its own surface, which the depth buffer knows only so well.
        var origin = P + N * (0.001f * abs(P.z));
        var reach = furthest;
        if (direction.z > 0.0f)
        {
            // Towards the camera, but not past it.
            reach = min(reach, 0.99f * max(-nearPlane - origin.z, 0.0f) / direction.z);
        }

        var start = ScreenPositionOf(origin);
        var hit = Follow(start, ScreenPositionOf(origin + direction * reach) - start);
        if (hit.Position.z <= 0.0f)
        {
            return nothing;
        }

        // What is seen there is a front, and this ray would come from behind it: mostly the round thing it just left.
        var normalThere = textureLoad(uWorldNormal, vec2i(floor(hit.Position.xy)), 0).xyz * 2.0f - 1.0f;
        if (dot((ub.View * vec4(normalThere, 0.0f)).xyz, direction) > 0.0f)
        {
            return nothing;
        }

        var there = ViewPositionAt(hit.Position.xy, hit.Position.z);
        var previousClip = ub.ViewToPreviousClip * vec4(there, 1.0f);
        if (previousClip.w <= 0.0f)
        {
            return nothing;
        }

        var uv = previousClip.xy / previousClip.w * vec2(0.5f, -0.5f) + 0.5f;
        if (uv.x < 0.0f || uv.y < 0.0f || uv.x >= 1.0f || uv.y >= 1.0f)
        {
            return nothing;
        }

        // The pixels of an outline are mixed with what is behind, and rays that pass behind a thing all end there. So the color
        // is taken further inside: away from the pixels that show something else.
        var previousPixel = vec2i(floor(uv * ub.ViewportSize));
        var left = ShowedDistance(previousPixel - vec2i(1, 0), previousClip.w);
        var right = ShowedDistance(previousPixel + vec2i(1, 0), previousClip.w);
        var above = ShowedDistance(previousPixel - vec2i(0, 1), previousClip.w);
        var below = ShowedDistance(previousPixel + vec2i(0, 1), previousClip.w);
        if (left + right + above + below + ShowedDistance(previousPixel, previousClip.w) == 0.0f)
        {
            return nothing;
        }

        var inside = vec2(right - left, below - above);
        var color = textureSampleLevel(uPreviousColor, uSampler, uv + 2.0f * inside / ub.ViewportSize, 0.0f);
        if (color.a < 0.1f)
        {
            return nothing;
        }

        // Reflections end at the border of the screen; fade out before that.
        var border = min(hit.Position.xy, ub.ViewportSize - hit.Position.xy) / ub.ViewportSize;
        var counts = smoothstep(0.0f, 0.12f, min(border.x, border.y)) *
                     (1.0f - smoothstep(0.75f * ub.MaxRoughness, ub.MaxRoughness, roughness));
        var distance = length(there - P);
        var light = FogCommon.FoggedReflection(ubFog, ubSky.C0.rgb, color.rgb / color.a, (ub.InverseView * vec4(P, 1.0f)).xyz,
            (ub.InverseView * vec4(direction, 0.0f)).xyz, length(P), distance);
        return new TraceTargets(vec4(min(light, vec3(1000.0f)) * counts, counts), distance);
    }
}
