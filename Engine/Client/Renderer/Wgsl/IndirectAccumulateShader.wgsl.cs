using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Averages <see cref="VisibilityBitmaskShader"/>'s output over the last frames, at its half resolution. Every frame
/// searches in other directions, so the average has many times the samples of one frame. What a texel shows is looked up
/// where it was last frame, and starts over where something else was in front of it.
/// </summary>
[GenerateShader]
public partial class IndirectAccumulateShader
{
    public partial struct AccumulateUniforms(
        mat4 inverseProjection,
        // This frame's view space to last frame's clip space.
        mat4 viewToPreviousClip,
        // Full resolution, the size of the depth inputs.
        vec2 viewportSize,
        // Previous frame's reversed-Z projection parameters: linearDepth = scale / (depth + offset).
        f32 previousDepthScale,
        f32 previousDepthOffset,
        // 0 when there is no last frame to continue from.
        u32 hasHistory,
        // The average covers about this many frames: more is calmer, but slower to follow lights that change.
        f32 maxFrames,
        u32 padding0,
        u32 padding1
    );

    public partial struct FullscreenVaryings(
        [Builtin("position")] vec4 position
    );

    public partial struct AccumulateTargets(
        vec4 light,
        // How many frames are in the average.
        f32 frames
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private AccumulateUniforms ub;

    // Half resolution, as are the two histories; each texel stands for the top-left pixel of its 2x2 block.
    [Group(0)] private readonly texture_2d<f32> uNoisy = null!;
    [Group(0)] private readonly texture_2d<f32> uHistory = null!;
    [Group(0)] private readonly texture_2d<f32> uHistoryFrames = null!;
    [Group(0)] private readonly texture_depth_2d uDepth = null!;
    [Group(0)] private readonly texture_depth_2d uPreviousDepth = null!;

    [VertexShader]
    public FullscreenVaryings vs_main([Builtin("vertex_index")] u32 vertexIndex)
    {
        var uv = vec2f(f32((vertexIndex << 1) & 2u), f32(vertexIndex & 2u));
        return new FullscreenVaryings(vec4f(uv * 2.0f - 1.0f, 0.0f, 1.0f));
    }

    [FragmentShader]
    public AccumulateTargets fs_main(FullscreenVaryings v)
    {
        var texel = vec2i(floor(v.Position.xy));
        var current = textureLoad(uNoisy, texel, 0);
        var pixel = vec2f(f32(texel.x), f32(texel.y)) * 2.0f + 0.5f;
        var depth = textureLoad(uDepth, texel * 2, 0);
        if (ub.HasHistory == 0u || depth <= 0.0f)
        {
            return new AccumulateTargets(current, 1.0f);
        }

        var uv = pixel / ub.ViewportSize;
        var position = ub.InverseProjection * vec4(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f, depth, 1.0f);
        var previousClip = ub.ViewToPreviousClip * vec4(position.xyz / position.w, 1.0f);
        if (previousClip.w <= 0.0f)
        {
            return new AccumulateTargets(current, 1.0f);
        }

        // Bilinear by hand, because each of the four texels counts only if it showed the same surface.
        var previousPixel = (previousClip.xy / previousClip.w * vec2(0.5f, -0.5f) + 0.5f) * ub.ViewportSize;
        var at = (previousPixel - 0.5f) * 0.5f;
        var corner = floor(at);
        var part = at - corner;
        var size = vec2i(textureDimensions(uHistory));
        var tolerance = max(0.05f * previousClip.w, 0.05f);
        var light = vec4(0.0f);
        var frames = 0.0f;
        var total = 0.0f;
        for (var i = 0; i < 4; i++)
        {
            var side = vec2i(i & 1, i >> 1);
            var source = vec2i(corner) + side;
            if (source.x < 0 || source.y < 0 || source.x >= size.x || source.y >= size.y)
            {
                continue;
            }

            var previousDepth = textureLoad(uPreviousDepth, source * 2, 0);
            if (previousDepth <= 0.0f)
            {
                continue;
            }

            var previousDistance = ub.PreviousDepthScale / (previousDepth + ub.PreviousDepthOffset);
            if (abs(previousDistance - previousClip.w) > tolerance)
            {
                continue;
            }

            var share = mix(vec2(1.0f) - part, part, vec2f(f32(side.x), f32(side.y)));
            var weight = share.x * share.y;
            light += textureLoad(uHistory, source, 0) * weight;
            frames += textureLoad(uHistoryFrames, source, 0).x * weight;
            total += weight;
        }

        if (total < 0.01f)
        {
            return new AccumulateTargets(current, 1.0f);
        }

        var count = min(frames / total + 1.0f, ub.MaxFrames);
        return new AccumulateTargets(mix(light / total, current, 1.0f / count), count);
    }
}
