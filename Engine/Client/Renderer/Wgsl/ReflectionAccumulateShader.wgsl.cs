using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Averages <see cref="ReflectionTraceShader"/>'s rays, first those of neighbours on the same surface and then those of the
/// last frames. What a surface mirrors moves over it when the camera does, so the last frames are looked up where the
/// mirrored thing seemed to be, the more so the smoother the surface.
/// </summary>
[GenerateShader]
[WgslImport(typeof(ShaderCommon))]
public partial class ReflectionAccumulateShader
{
    public partial struct AccumulateUniforms(
        mat4 inverseProjection,
        // This frame's view space to last frame's clip space.
        mat4 viewToPreviousClip,
        vec2 viewportSize,
        // Reversed-Z projection parameters: linearDepth = scale / (depth + offset).
        f32 depthScale,
        f32 depthOffset,
        // 0 when there is no last frame to continue from.
        u32 hasHistory,
        f32 maxFrames,
        f32 maxRoughness,
        u32 frame
    );

    public partial struct FullscreenVaryings(
        [Builtin("position")] vec4 position
    );

    public partial struct AccumulateTargets(
        // As in ReflectionTraceShader.
        vec4 light,
        // How many frames are in the average, and the view depth of the surface.
        vec2 framesAndDistance
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private AccumulateUniforms ub;

    [Group(0)] private readonly texture_2d<f32> uLight = null!;
    [Group(0)] private readonly texture_2d<f32> uRayDistance = null!;
    [Group(0)] private readonly texture_2d<f32> uHistory = null!;
    [Group(0)] private readonly texture_2d<f32> uHistoryFrames = null!;
    [Group(0)] private readonly texture_depth_2d uDepth = null!;
    [Group(0)] private readonly texture_2d<f32> uWorldNormal = null!;
    // Roughness in g.
    [Group(0)] private readonly texture_2d<f32> uSurface = null!;

    [VertexShader]
    public FullscreenVaryings vs_main([Builtin("vertex_index")] u32 vertexIndex)
    {
        var uv = vec2f(f32((vertexIndex << 1) & 2u), f32(vertexIndex & 2u));
        return new FullscreenVaryings(vec4f(uv * 2.0f - 1.0f, 0.0f, 1.0f));
    }

    private f32 DistanceOf(f32 depth)
    {
        return ub.DepthScale / max(depth + ub.DepthOffset, 1e-9f);
    }

    private static f32 LuminanceOf(vec3 light)
    {
        return dot(light, vec3(0.2126f, 0.7152f, 0.0722f));
    }

    [FragmentShader]
    public AccumulateTargets fs_main(FullscreenVaryings v)
    {
        var pixel = vec2i(floor(v.Position.xy));
        var size = vec2i(textureDimensions(uLight));
        var depth = textureLoad(uDepth, pixel, 0);
        var distance = DistanceOf(depth);
        if (depth <= 0.0f)
        {
            return new AccumulateTargets(vec4(0.0f), vec2(0.0f));
        }

        var roughness = textureLoad(uSurface, pixel, 0).g;
        if (roughness >= ub.MaxRoughness)
        {
            return new AccumulateTargets(vec4(0.0f), vec2(0.0f, distance));
        }

        // Neighbours mirror nearly the same, unless the surface is smooth enough to show the difference.
        const i32 neighbours = 8;
        const f32 goldenAngle = 2.39996323f;
        var N = textureLoad(uWorldNormal, pixel, 0).xyz * 2.0f - 1.0f;
        var radius = 6.0f * smoothstep(0.05f, 0.35f, roughness);
        var turn = ShaderCommon.NoiseAngle(v.Position.xy + 5.588238f * f32(ub.Frame & 63u));
        var center = textureLoad(uLight, pixel, 0);
        var centerWeight = 1.0f / (1.0f + LuminanceOf(center.rgb));
        var sum = center * centerWeight;
        var total = centerWeight;
        var mean = center;
        var square = center * center;
        var count = 1.0f;
        // Only of rays that met something: between a near thing and nothing, the near one is what moves.
        var hits = center.a * centerWeight;
        var rayDistance = textureLoad(uRayDistance, pixel, 0).r * hits;
        for (var i = 1; i <= neighbours; i++)
        {
            var angle = f32(i) * goldenAngle + turn;
            var offset = vec2(cos(angle), sin(angle)) * (max(radius, 1.5f) * sqrt(f32(i) / f32(neighbours)));
            var at = clamp(vec2i(floor(v.Position.xy + offset)), vec2i(0), size - 1);
            var sample = textureLoad(uLight, at, 0);
            // For the range the history may be in, neighbours count whatever the surface is like.
            mean += sample;
            square += sample * sample;
            count += 1.0f;

            var otherDistance = DistanceOf(textureLoad(uDepth, at, 0));
            var other = textureLoad(uWorldNormal, at, 0).xyz * 2.0f - 1.0f;
            var otherRoughness = textureLoad(uSurface, at, 0).g;
            var weight = pow(clamp(dot(N, other), 0.0f, 1.0f), 32.0f) *
                         exp(-8.0f * abs(otherRoughness - roughness) - 20.0f * abs(otherDistance - distance) / distance) /
                         (1.0f + LuminanceOf(sample.rgb));
            weight = select(0.0f, weight, radius > 0.5f);
            sum += sample * weight;
            total += weight;
            hits += sample.a * weight;
            rayDistance += textureLoad(uRayDistance, at, 0).r * sample.a * weight;
        }

        var current = sum / total;
        rayDistance = select(1000.0f, rayDistance / max(hits, 1e-6f), hits > 1e-3f * total);
        mean = mean / count;
        var deviation = sqrt(max(square / count - mean * mean, vec4(0.0f)));
        if (ub.HasHistory == 0u)
        {
            return new AccumulateTargets(current, vec2(1.0f, distance));
        }

        var uv = v.Position.xy / ub.ViewportSize;
        var position = ub.InverseProjection * vec4(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f, depth, 1.0f);
        var P = position.xyz / position.w;
        // In a mirror, things seem to be as far behind it as they are in front.
        var behind = rayDistance * (1.0f - smoothstep(0.1f, 0.5f, roughness));
        var previousClip = ub.ViewToPreviousClip * vec4(P + normalize(P) * behind, 1.0f);
        var surfaceClip = ub.ViewToPreviousClip * vec4(P, 1.0f);
        if (previousClip.w <= 0.0f || surfaceClip.w <= 0.0f)
        {
            return new AccumulateTargets(current, vec2(1.0f, distance));
        }

        // Bilinear by hand, because each of the four texels counts only if it showed the same surface.
        var previousPixel = (previousClip.xy / previousClip.w * vec2(0.5f, -0.5f) + 0.5f) * ub.ViewportSize - 0.5f;
        var corner = floor(previousPixel);
        var part = previousPixel - corner;
        var tolerance = max(0.1f * surfaceClip.w, 0.05f);
        var light = vec4(0.0f);
        var frames = 0.0f;
        var found = 0.0f;
        for (var i = 0; i < 4; i++)
        {
            var side = vec2i(i & 1, i >> 1);
            var source = vec2i(corner) + side;
            if (source.x < 0 || source.y < 0 || source.x >= size.x || source.y >= size.y)
            {
                continue;
            }

            var before = textureLoad(uHistoryFrames, source, 0).rg;
            if (before.x <= 0.0f || abs(before.y - surfaceClip.w) > tolerance)
            {
                continue;
            }

            var share = mix(vec2(1.0f) - part, part, vec2f(f32(side.x), f32(side.y)));
            var weight = share.x * share.y;
            light += textureLoad(uHistory, source, 0) * weight;
            frames += before.x * weight;
            found += weight;
        }

        if (found < 0.01f)
        {
            return new AccumulateTargets(current, vec2(1.0f, distance));
        }

        // What the neighbourhood doesn't show any more is gone.
        var slack = 2.0f * deviation + 0.02f * mean + 0.002f;
        light = clamp(light / found, mean - slack, mean + slack);
        var n = min(frames / found + 1.0f, ub.MaxFrames);
        return new AccumulateTargets(mix(light, current, 1.0f / n), vec2(n, distance));
    }
}
