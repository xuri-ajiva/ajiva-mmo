using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>Draws the discs of small bright things that <see cref="DefocusSplitShader"/> took out of the picture, added up.</summary>
[GenerateShader]
[WgslImport(typeof(DefocusUniforms))]
[WgslImport(typeof(DefocusedLamp))]
[WgslImport(typeof(DefocusedLampsBuffer))]
public partial class DefocusLampShader
{
    public partial struct Varyings(
        [Builtin("position")] vec4 position,
        vec2 offset,
        f32 radius,
        vec3 light
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private DefocusUniforms ub;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private DefocusedLampsBuffer lamps;

    [Group(0)] private readonly texture_2d<f32> uHalf = null!;

    [VertexShader]
    public Varyings vs_main([Builtin("vertex_index")] u32 vertexIndex, [Builtin("instance_index")] u32 instanceIndex)
    {
        if (instanceIndex >= ub.MostLamps)
        {
            return new Varyings(vec4(0.0f, 0.0f, 0.0f, 1.0f), vec2(0.0f), 0.0f, vec3(0.0f));
        }

        var lamp = lamps.Items[instanceIndex];
        // Two triangles: corners 0 1 2, 2 1 3.
        var corner = vertexIndex;
        if (vertexIndex == 3u || vertexIndex == 4u)
        {
            corner = 5u - vertexIndex;
        }
        else if (vertexIndex == 5u)
        {
            corner = 3u;
        }

        var offset = (vec2(f32(corner & 1u), f32(corner >> 1)) * 2.0f - 1.0f) * (lamp.Radius + 1.0f);
        var ndc = (lamp.Position + offset) / ub.Size * vec2(2.0f, -2.0f) + vec2(-1.0f, 1.0f);
        return new Varyings(vec4(ndc, 0.0f, 1.0f), offset, lamp.Radius, lamp.Light.rgb);
    }

    [FragmentShader]
    public vec4 fs_main(Varyings v)
    {
        var apart = length(v.Offset);
        var disc = clamp(v.Radius + 0.5f - apart, 0.0f, 1.0f);
        // Lenses put a little more light into the rim. On average over the disc it is 1.
        var rim = 0.85f + 0.3f * (apart * apart) / (v.Radius * v.Radius);
        // Things that are less out of focus than the lamp stand before it and hide it. What is in focus is put on top
        // of all of this anyway, and its edge needs what is behind it.
        var own = textureLoad(uHalf, vec2i(floor(v.Position.xy)), 0).a;
        var visible = 1.0f;
        if (own > 1.0f)
        {
            visible = smoothstep(0.5f, 0.75f, own / v.Radius);
        }

        return vec4(v.Light * (disc * rim * visible), 0.0f);
    }
}
