using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Adds up <see cref="FogScatterShader"/>'s cells from the camera on: each cell of the result holds the light of all the
/// fog up to its far end (rgb) and how much of what is behind still gets through (alpha).
/// </summary>
[GenerateShader]
[WgslImport(typeof(FogUniforms))]
[WgslImport(typeof(FogCommon))]
public partial class FogIntegrateShader
{
    [Group(0), BindingMode(BindingType.Uniform)]
    private FogUniforms ub;

    [Group(0)] private readonly texture_3d<f32> uCells = null!;
    [Group(0)] private readonly texture_storage_3d<rgba16float, write> uFog = null!;

    [ComputeShader]
    [WorkgroupSize(8, 8)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        var counts = textureDimensions(uFog);
        if (id.x < counts.x && id.y < counts.y)
        {
            var uv = (vec2(f32(id.x), f32(id.y)) + 0.5f) / vec2(f32(counts.x), f32(counts.y));
            // Cells are measured along the view's axis, light goes along the ray.
            var stretch = length(ub.Forward + ub.Right * (uv.x * 2.0f - 1.0f) + ub.Up * (1.0f - uv.y * 2.0f));
            var light = vec3(0.0f);
            var passing = 1.0f;
            for (var z = 0u; z < counts.z; z++)
            {
                var cell = textureLoad(uCells, vec3u(id.x, id.y, z), 0);
                var thickness = (FogCommon.FogDepthAt(ub.Distance, f32(z + 1u) / f32(counts.z)) -
                                 FogCommon.FogDepthAt(ub.Distance, f32(z) / f32(counts.z))) * stretch;
                var optical = cell.a * thickness;
                var through = exp(-optical);
                // The fog of a cell also dims its own light (Hillaire, "Physically Based and Unified Volumetric
                // Rendering in Frostbite", 2015).
                var factor = select((1.0f - through) / max(cell.a, 1e-6f), thickness * (1.0f - 0.5f * optical), optical < 1e-4f);
                light += cell.rgb * (passing * factor);
                passing = passing * through;
                textureStore(uFog, vec3u(id.x, id.y, z), vec4(light, passing));
            }
        }
    }
}
