using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// The sky's light on a matt surface, as nine spherical harmonics coefficients per color (Ramamoorthi and Hanrahan, "An
/// Efficient Representation for Irradiance Environment Maps", 2001). Their constants are multiplied in and the result is
/// divided by pi, so evaluating them gives what a white surface reflects.
/// </summary>
[GenerateShader]
[WgslImport(typeof(ShaderCommon))]
public partial class SkyIrradianceShader
{
    public partial struct Coefficients(
        vec4[] items
    );

    // A coarse level of the sky.
    [Group(0)] private readonly texture_2d_array<f32> uSky = null!;

    [Group(0), BindingMode(BindingType.Storage)]
    private Coefficients coefficients;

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
        var size = textureDimensions(uSky);
        for (var face = 0u; face < 6u; face++)
        {
            for (var y = 0u; y < size.y; y++)
            {
                for (var x = 0u; x < size.x; x++)
                {
                    var toTexel = ShaderCommon.DirectionOf(vec3u(x, y, face), f32(size.x));
                    // Texels near a face's edge cover less of the sphere.
                    var angle = pow(dot(toTexel, toTexel), -1.5f);
                    var d = normalize(toTexel);
                    var light = textureLoad(uSky, vec2u(x, y), face, 0).rgb * angle;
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

        var scale = 4.0f * 3.14159265359f / total;
        coefficients.Items[0] = vec4(c0 * (0.0795775f * scale), 0.0f);
        coefficients.Items[1] = vec4(c1 * (0.1591549f * scale), 0.0f);
        coefficients.Items[2] = vec4(c2 * (0.1591549f * scale), 0.0f);
        coefficients.Items[3] = vec4(c3 * (0.1591549f * scale), 0.0f);
        coefficients.Items[4] = vec4(c4 * (0.2984155f * scale), 0.0f);
        coefficients.Items[5] = vec4(c5 * (0.2984155f * scale), 0.0f);
        coefficients.Items[6] = vec4(c6 * (0.0248680f * scale), 0.0f);
        coefficients.Items[7] = vec4(c7 * (0.2984155f * scale), 0.0f);
        coefficients.Items[8] = vec4(c8 * (0.0746039f * scale), 0.0f);
    }
}
