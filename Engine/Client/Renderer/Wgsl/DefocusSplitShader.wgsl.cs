using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Splits the picture into what is behind the focus and what is before it, both premultiplied by how much of a pixel
/// belongs there. Small bright things behind the focus are taken out, to be drawn as discs of their own
/// (<see cref="DefocusLampShader"/>): <see cref="DefocusGatherShader"/> looks at too few pixels to find them everywhere
/// their disc reaches.
/// </summary>
[GenerateShader]
[WgslImport(typeof(DefocusUniforms))]
[WgslImport(typeof(DefocusedLamp))]
[WgslImport(typeof(DefocusedLampsBuffer))]
[WgslImport(typeof(AtomicU32Buffer))]
[WgslImport(typeof(DefocusCommon))]
public partial class DefocusSplitShader
{
    [Group(0), BindingMode(BindingType.Uniform)]
    private DefocusUniforms ub;

    [Group(0)] private readonly texture_2d<f32> uHalf = null!;
    // Of uHalf, from half its size on.
    [Group(0)] private readonly texture_2d<f32> uPyramid = null!;
    [Group(0)] private readonly sampler uLinear = null!;
    [Group(0)] private readonly texture_storage_2d<rgba16float, write> uBehind = null!;
    [Group(0)] private readonly texture_storage_2d<rgba16float, write> uBefore = null!;

    [Group(0), BindingMode(BindingType.Storage)]
    private DefocusedLampsBuffer lamps;

    // Arguments of an indirect draw, with an instance per lamp.
    [Group(0), BindingMode(BindingType.Storage)]
    private AtomicU32Buffer arguments;

    private void Store(ivec2 pixel, vec4 color, f32 kept)
    {
        var behind = smoothstep(0.25f, 1.0f, color.a);
        var before = smoothstep(0.25f, 1.0f, -color.a);
        textureStore(uBehind, vec2u(pixel), vec4(color.rgb * kept, 1.0f) * behind);
        textureStore(uBefore, vec2u(pixel), vec4(color.rgb, 1.0f) * before);
    }

    [ComputeShader]
    [WorkgroupSize(8, 8)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        // Four pixels at a time, which make one lamp.
        var size = vec2i(textureDimensions(uHalf));
        var p0 = vec2i(id.xy) * 2;
        if (p0.x < size.x && p0.y < size.y)
        {
            var p1 = p0 + vec2i(1, 0);
            var p2 = p0 + vec2i(0, 1);
            var p3 = p0 + vec2i(1, 1);
            var c0 = textureLoad(uHalf, p0, 0);
            var c1 = textureLoad(uHalf, min(p1, size - 1), 0);
            var c2 = textureLoad(uHalf, min(p2, size - 1), 0);
            var c3 = textureLoad(uHalf, min(p3, size - 1), 0);
            var kept = 1.0f;
            var radius = min(min(c0.a, c1.a), min(c2.a, c3.a));
            if (ub.Blur == 2u /* DefocusBlur.Bokeh */ && radius > 2.0f)
            {
                var light = c0.rgb + c1.rgb + c2.rgb + c3.rgb;
                var bright = DefocusCommon.Brightness(light);
                // What its disc adds to each pixel decides whether it is worth it.
                var perPixel = 1.0f / (3.14159265f * radius * radius);
                var around = textureSampleLevel(uPyramid, uLinear, vec2f(p0 + 1) / vec2f(size), 2.0f).rgb;
                var stands = bright / max(4.0f * DefocusCommon.Brightness(around), 1e-4f);
                var share = smoothstep(0.004f, 0.012f, bright * perPixel) * smoothstep(1.5f, 3.0f, stands);
                if (share > 0.0f)
                {
                    var place = atomicAdd(ref arguments.Items[1], 1u);
                    if (place < ub.MostLamps)
                    {
                        kept = 1.0f - share;
                        var weights = vec4(DefocusCommon.Brightness(c0.rgb), DefocusCommon.Brightness(c1.rgb),
                            DefocusCommon.Brightness(c2.rgb), DefocusCommon.Brightness(c3.rgb));
                        var middle = vec2(weights.y + weights.w, weights.z + weights.w) / dot(weights, vec4(1.0f));
                        lamps.Items[place] = new DefocusedLamp(vec2f(p0) + 0.5f + middle, radius, 0.0f,
                            vec4(light * (share * perPixel), 0.0f));
                    }
                }
            }

            Store(p0, c0, kept);
            Store(p1, c1, kept);
            Store(p2, c2, kept);
            Store(p3, c3, kept);
        }
    }
}
