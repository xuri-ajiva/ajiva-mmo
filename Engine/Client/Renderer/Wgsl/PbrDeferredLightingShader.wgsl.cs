using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

// todo     Tile-Based Lighting: In the future, look into "Clustered Deferred" or "Tiled Deferred." You divide the screen into 16x16 tiles, figure out which lights touch that tile in a Compute Shader, and the pixel shader only loops those lights. It's 10x faster for high light counts.

[GenerateShader]
[WgslImport(typeof(LightData))]
[WgslImport(typeof(LightsBuffer))]
[WgslImport(typeof(SkyDiffuseUniforms))]
[WgslImport(typeof(ProbeData))]
[WgslImport(typeof(ProbesBuffer))]
[WgslImport(typeof(ShaderCommon))]
[WgslImport(typeof(SkyDiffuseCommon))]
[WgslImport(typeof(ProbeCommon))]
public partial class PbrDeferredLightingShader
{
    public partial struct Varyings(
        [Builtin("position")] vec4 position,
        vec2 screenCoord
    );

    public partial struct SceneUniforms(
        mat4 inverseProjection,
        mat4 inverseView,
        vec3 cameraPositionWorld,
        u32 lightCount,
        vec3 ambientColor,
        u32 padding0
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private SceneUniforms ubScene;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private LightsBuffer lightsBuffer;

    [Group(0), BindingMode(BindingType.Uniform)]
    private SkyDiffuseUniforms ubSky;

    // The sky as surfaces reflect it, from SkyPipeline: the rougher, the higher the level.
    [Group(0)] private readonly texture_cube<f32> uSkyReflection = null!;

    [Group(0), BindingMode(BindingType.Filtering)]
    private readonly sampler uSkySampler = null!;

    // Local room reflection and irradiance probes from ProbePipeline.
    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ProbesBuffer probesBuffer;

    [Group(0)] private readonly texture_cube_array<f32> uProbeReflections = null!;

    // G-Buffer Inputs
    [Group(1)] private readonly texture_2d<f32> uBaseColorAlpha = null!;
    [Group(1)] private readonly texture_2d<f32> uWorldNormal = null!;
    [Group(1)] private readonly texture_2d<f32> uMetallicRoughnessAO = null!; // MRA
    [Group(1)] private readonly texture_depth_2d uDepth = null!;


    // Reconstruct world position from depth and screen coordinates
    private vec3 WorldPositionFromDepth(f32 depth, vec2 screen_coord)
    {
        // Convert screen coord (0-1) to NDC (-1 to 1)
        var ndc_xy = screen_coord * 2.0f - 1.0f;
        // Depth is typically 0-1 in WebGPU/DX, already NDC z for projection
        var ndc_pos = vec4(ndc_xy.x, ndc_xy.y, depth, 1.0f);

        // Unproject back to view space
        var view_pos = ubScene.InverseProjection * ndc_pos;
        // Perspective divide
        view_pos = view_pos / view_pos.w;

        // Transform to world space
        var world_pos = ubScene.InverseView * view_pos;
        return world_pos.xyz;
    }

    [VertexShader]
    public Varyings vs_main([Builtin("vertex_index")] u32 vertex_index)
    {
        // Standard fullscreen triangle trick
        var uv = vec2f(f32((vertex_index << 1) & 2u), f32(vertex_index & 2u));
        var pos = vec4f(uv * 2.0f - 1.0f, 0.0f, 1.0f);
        
        return new Varyings(pos, uv);
    }

    [FragmentShader]
    public vec4 fs_main(Varyings v)
    {
        var texelCoord = vec2i(floor(v.Position.xy));

        // Sample G-Buffer
        var gbuf_BaseColorAlpha = textureLoad(uBaseColorAlpha, texelCoord, 0);
        var gbuf_WorldNormal = textureLoad(uWorldNormal, texelCoord, 0);
        var gbuf_MRA = textureLoad(uMetallicRoughnessAO, texelCoord, 0);
        //var gbuf_Emissive = textureLoad(uEmissive, texelCoord, 0);
        var depth = textureLoad(uDepth, texelCoord, 0);

        // Skip skybox/background pixels
        // ReSharper disable once CompareOfFloatsByEqualityOperator
        if (depth == 0.0)
        {
            discard(); // Or return background
        }

        // Decode G-Buffer data
        var baseColor = gbuf_BaseColorAlpha.rgb;
        var alpha = gbuf_BaseColorAlpha.a; // May not be needed here unless using for masking lights
        var N = normalize(gbuf_WorldNormal.xyz * 2.0f - 1.0f); // Decode world normal
        var metallic = gbuf_MRA.r;
        var roughness = gbuf_MRA.g;
        var ao = gbuf_MRA.b;
        //var emissive = gbuf_Emissive.rgb;

        // Reconstruct World Position (pass ubScene by ref if needed)
        var P = WorldPositionFromDepth(depth, v.ScreenCoord);

        // Calculate View Vector
        var V = normalize(ubScene.CameraPositionWorld - P);

        // Calculate F0 (base reflectivity at normal incidence)
        var F0_dielectric = new vec3(0.04f);
        var F0 = mix(F0_dielectric, baseColor, metallic); // Assuming BuiltIn.mix

        // Initialize Outgoing Radiance (Lo)
        var Lo = vec3(0.0f); // Use vec3.Zero

        // Loop through lights
        for (var i = 0u; i < ubScene.LightCount; i++) // Use uint for loop to match WGSL
        {
            // Access light data (Generator needs to handle array access lightsBuffer.Lights[i])
            var light = lightsBuffer.Lights[i]; // Assuming direct access works

            // Calculate Light Vector (L) and Attenuation
            vec3 L;
            f32 attenuation;
            f32 distanceSqr; // Use squared distance to avoid sqrt initially

            if (light.Type == 0u)
            {
                // Directional Light
                L = normalize(-light.Position); // Direction is stored, negate for L vector
                attenuation = 1.0f; // No distance attenuation
            }
            else
            {
                // Point Light
                var L_unnormalized = light.Position - P;
                distanceSqr = dot(L_unnormalized, L_unnormalized); // Use dot for length squared
                var radiusSqr = light.Radius * light.Radius;

                if (distanceSqr > radiusSqr)
                {
                    continue; // Light doesn't reach this pixel
                }

                L = normalize(L_unnormalized);

                // Attenuation calculations
                var distance = sqrt(distanceSqr); // Calculate sqrt only when needed
                var falloff = pow(max(0.0f, 1.0f - pow(distance / light.Radius, 4.0f)), 2.0f);
                // Avoid division by zero for attenuation denominator
                attenuation = falloff / max(distanceSqr, 1e-5f);
            }

            Lo += ShaderCommon.ShadePbr(N, V, L, light.Color * attenuation, baseColor, metallic, roughness);
        } // End light loop

        const f32 lastSkyLevel = 5.0f; // SkyPipeline.ReflectionLevels - 1
        var reflectedShare = ShaderCommon.ReflectedShare(clamp(dot(N, V), 0.0f, 1.0f), roughness);
        var reflectDir = reflect(-V, N);
        var skyReflectionRaw = textureSampleLevel(uSkyReflection, uSkySampler, reflectDir, roughness * lastSkyLevel).rgb;
        var skyDiffuseRaw = SkyDiffuseCommon.SkyDiffuse(ubSky, N);
        var envReflection = vec3(0.0f);
        var envDiffuse = vec3(0.0f);
        var probeRemaining = 1.0f;
        for (var pi = 0u; pi < probesBuffer.Count && probeRemaining > 1e-4f; pi++)
        {
            var slot = ProbeCommon.ProbeSlot(probesBuffer.Order0, probesBuffer.Order1, pi);
            var probe = probesBuffer.Items[slot];
            var pw = ProbeCommon.ProbeWeight(probe, P);
            if (pw > 0.0f)
            {
                var take = min(pw, probeRemaining);
                var boxDir = ProbeCommon.BoxProjectedDirection(probe, P, reflectDir);
                envReflection += textureSampleLevel(uProbeReflections, uSkySampler, boxDir, slot, roughness * lastSkyLevel).rgb * take;
                envDiffuse += ProbeCommon.ProbeDiffuse(probe, N) * take;
                probeRemaining = probeRemaining - take;
            }
        }

        envReflection += skyReflectionRaw * probeRemaining;
        envDiffuse += skyDiffuseRaw * probeRemaining;
        var skyReflection = envReflection + ubScene.AmbientColor;
        Lo += skyReflection * (F0 * reflectedShare.x + reflectedShare.y) * ao;
        // What a surface mirrors can't light the matt part below; metals have none.
        Lo += (envDiffuse + ubScene.AmbientColor) * baseColor *
              (ao * (1.0f - metallic) * (1.0f - 0.04f * reflectedShare.x - reflectedShare.y));

        // Linear scene light; the compositor tone maps it.
        return new vec4(ShaderCommon.StorableLight(Lo), 1.0f);
    }
}
