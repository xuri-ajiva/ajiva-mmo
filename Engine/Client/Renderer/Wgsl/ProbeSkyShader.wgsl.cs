using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Copies the open sky cubemap into all 6 faces of a probe capture cubemap before static room geometry is drawn over it,
/// so windows and courtyards capture the sky while walls and ceilings occlude it.
/// </summary>
[GenerateShader]
[WgslImport(typeof(ShaderCommon))]
public partial class ProbeSkyShader
{
    [Group(0)] private readonly texture_cube<f32> uSky = null!;

    [Group(0), BindingMode(BindingType.Filtering)]
    private readonly sampler uSampler = null!;

    [Group(0)] private readonly texture_storage_2d_array<rgba16float, write> uTarget = null!;

    [ComputeShader]
    [WorkgroupSize(8, 8)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        var size = textureDimensions(uTarget);
        if (id.x < size.x && id.y < size.y)
        {
            var dir = normalize(ShaderCommon.DirectionOf(id, f32(size.x)));
            var sky = textureSampleLevel(uSky, uSampler, dir, 0.0f).rgb;
            textureStore(uTarget, id.xy, id.z, vec4(sky, 1.0f));
        }
    }
}
