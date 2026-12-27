using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Projects a coarse mip of a captured probe cubemap into 9 spherical harmonic irradiance bands and writes them directly
/// into <see cref="ProbesBuffer"/> at <c>ub.ProbeIndex</c> without a CPU readback.
/// </summary>
[GenerateShader]
[WgslImport(typeof(ProbeData))]
[WgslImport(typeof(ProbesBuffer))]
[WgslImport(typeof(ProbeIrradianceUniform))]
[WgslImport(typeof(ShaderCommon))]
public partial class ProbeIrradianceShader
{
    [Group(0), BindingMode(BindingType.Uniform)]
    private ProbeIrradianceUniform ubIrradiance;

    [Group(0)] private readonly texture_2d_array<f32> uSource = null!;

    [Group(0), BindingMode(BindingType.Storage)]
    private ProbesBuffer probes;

    [ComputeShader]
    [WorkgroupSize(1)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        var c0 = vec3(0.0f);
        var c1 = vec3(0.0f);
        var c2 = vec3(0.0f);
        var c3 = vec3(0.0f);
        var c4 = vec3(0.0f);
        var c5 = vec3(0.0f);
        var c6 = vec3(0.0f);
        var c7 = vec3(0.0f);
        var c8 = vec3(0.0f);
        var total = 0.0f;
        var size = textureDimensions(uSource);
        for (var face = 0u; face < 6u; face++)
        {
            for (var y = 0u; y < size.y; y++)
            {
                for (var x = 0u; x < size.x; x++)
                {
                    var toTexel = ShaderCommon.DirectionOf(vec3u(x, y, face), f32(size.x));
                    var angle = pow(dot(toTexel, toTexel), -1.5f);
                    var d = normalize(toTexel);
                    var light = textureLoad(uSource, vec2u(x, y), face, 0).rgb * angle;
                    total += angle;
                    c0 += light;
                    c1 += light * d.y;
                    c2 += light * d.z;
                    c3 += light * d.x;
                    c4 += light * (d.x * d.y);
                    c5 += light * (d.y * d.z);
                    c6 += light * (3.0f * d.z * d.z - 1.0f);
                    c7 += light * (d.x * d.z);
                    c8 += light * (d.x * d.x - d.y * d.y);
                }
            }
        }

        var scale = 4.0f * 3.14159265359f / max(total, 1e-4f);
        var idx = ubIrradiance.ProbeIndex;
        probes.Items[idx].Sh0 = vec4(c0 * (0.0795775f * scale), 0.0f);
        probes.Items[idx].Sh1 = vec4(c1 * (0.1591549f * scale), 0.0f);
        probes.Items[idx].Sh2 = vec4(c2 * (0.1591549f * scale), 0.0f);
        probes.Items[idx].Sh3 = vec4(c3 * (0.1591549f * scale), 0.0f);
        probes.Items[idx].Sh4 = vec4(c4 * (0.2984155f * scale), 0.0f);
        probes.Items[idx].Sh5 = vec4(c5 * (0.2984155f * scale), 0.0f);
        probes.Items[idx].Sh6 = vec4(c6 * (0.0248680f * scale), 0.0f);
        probes.Items[idx].Sh7 = vec4(c7 * (0.2984155f * scale), 0.0f);
        probes.Items[idx].Sh8 = vec4(c8 * (0.0746039f * scale), 0.0f);
    }
}
