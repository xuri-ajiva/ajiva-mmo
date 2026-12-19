using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// The light of a clear sky from every direction, without the sun itself, into a cube map: sunlight that air and haze
/// scatter once on the way to a camera near the ground, plus a share for light scattered more often. Below the horizon
/// lies a plain grey ground.
/// </summary>
/// <remarks>
/// Densities and coefficients follow Bruneton and Neyret, "Precomputed Atmospheric Scattering" (2008), with the ozone of
/// Hillaire, "A Scalable and Production Ready Sky and Atmosphere Rendering Technique" (2020). Haze is twelve times as
/// dense as there: an optical depth of 0.064, as on an ordinary clear day, instead of 0.005. Lengths are in kilometres.
/// </remarks>
[GenerateShader]
public partial class SkyShader
{
    public partial struct SkyUniforms(
        vec3 toSun,
        f32 padding0,
        // Of the sun above the atmosphere, on a surface facing it.
        vec3 sunlight,
        f32 padding1
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private SkyUniforms ub;

    [Group(0)] private readonly texture_storage_2d_array<rgba16float, write> uFaces = null!;

    /// <summary>The direction through the middle of a texel of a cube map's face, not normalized.</summary>
    private static vec3 DirectionOf(uvec3 texel, f32 size)
    {
        var u = (f32(texel.x) + 0.5f) / size * 2.0f - 1.0f;
        var v = (f32(texel.y) + 0.5f) / size * 2.0f - 1.0f;
        if (texel.z == 0u)
        {
            return vec3(1.0f, -v, -u);
        }

        if (texel.z == 1u)
        {
            return vec3(-1.0f, -v, u);
        }

        if (texel.z == 2u)
        {
            return vec3(u, 1.0f, v);
        }

        if (texel.z == 3u)
        {
            return vec3(u, -1.0f, -v);
        }

        if (texel.z == 4u)
        {
            return vec3(u, -v, 1.0f);
        }

        return vec3(-u, -v, -1.0f);
    }

    /// <summary>How dense air, haze and ozone are at a height, relative to where each is densest.</summary>
    private static vec3 DensityAt(f32 height)
    {
        return vec3(exp(-height / 8.0f), exp(-height / 1.2f), max(0.0f, 1.0f - abs(height - 25.0f) / 15.0f));
    }

    /// <summary>What a density takes from light per kilometre.</summary>
    private static vec3 Extinction(vec3 density)
    {
        return vec3(0.005802f, 0.013558f, 0.0331f) * density.x + vec3(0.0533f) * density.y +
               vec3(0.00065f, 0.001881f, 0.000085f) * density.z;
    }

    /// <summary>The height above the ground at a distance along a ray.</summary>
    /// <param name="cosine">Between the ray and straight up, where it starts.</param>
    private static f32 HeightAt(f32 startHeight, f32 cosine, f32 distance)
    {
        const f32 ground = 6360.0f;
        var start = ground + startHeight;
        return sqrt(start * start + distance * distance + 2.0f * start * distance * cosine) - ground;
    }

    /// <summary>How far a ray goes to the top of the atmosphere.</summary>
    private static f32 DistanceToTop(f32 height, f32 cosine)
    {
        const f32 ground = 6360.0f;
        const f32 top = 100.0f;
        var b = (ground + height) * cosine;
        return -b + sqrt(max(b * b + (top - height) * (2.0f * ground + top + height), 0.0f));
    }

    /// <summary>How far a ray goes to the ground; negative when it passes it.</summary>
    private static f32 DistanceToGround(f32 height, f32 cosine)
    {
        const f32 ground = 6360.0f;
        var b = (ground + height) * cosine;
        var discriminant = b * b - height * (2.0f * ground + height);
        if (cosine >= 0.0f || discriminant < 0.0f)
        {
            return -1.0f;
        }

        return -b - sqrt(discriminant);
    }

    /// <summary>The share of sunlight that reaches a height.</summary>
    private static vec3 Sunlight(f32 height, f32 cosine)
    {
        const f32 steps = 6.0f;
        if (DistanceToGround(height, cosine) > 0.0f)
        {
            return vec3(0.0f);
        }

        var length = DistanceToTop(height, cosine);
        var depth = vec3(0.0f);
        var before = 0.0f;
        for (var i = 1.0f; i <= steps; i += 1.0f)
        {
            // Finer near the start, where the air is denser.
            var after = i / steps * (i / steps) * length;
            depth += Extinction(DensityAt(max(HeightAt(height, cosine, (before + after) * 0.5f), 0.0f))) * (after - before);
            before = after;
        }

        return exp(-depth);
    }

    [ComputeShader]
    [WorkgroupSize(8, 8)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        const f32 pi = 3.14159265359f;
        const f32 steps = 24.0f;
        const f32 cameraHeight = 0.05f;
        const f32 groundAlbedo = 0.25f;
        const f32 scatteredAgain = 0.6f; // Of the light scattered once, sent on in every direction alike.
        var view = normalize(DirectionOf(id, f32(textureDimensions(uFaces).x)));
        var ground = DistanceToGround(cameraHeight, view.y);
        var length = ground;
        if (ground < 0.0f)
        {
            length = DistanceToTop(cameraHeight, view.y);
        }

        var towardSun = dot(view, ub.ToSun);
        var airPhase = 3.0f / (16.0f * pi) * (1.0f + towardSun * towardSun);
        const f32 g = 0.8f;
        // Cornette-Shanks: haze scatters mostly forward, which makes the glow around the sun.
        var hazePhase = 3.0f / (8.0f * pi) * (1.0f - g * g) * (1.0f + towardSun * towardSun) /
                        ((2.0f + g * g) * pow(1.0f + g * g - 2.0f * g * towardSun, 1.5f));

        var light = vec3(0.0f);
        var through = vec3(1.0f);
        var before = 0.0f;
        for (var i = 1.0f; i <= steps; i += 1.0f)
        {
            var after = i / steps * (i / steps) * length;
            var step = after - before;
            var distance = (before + after) * 0.5f;
            before = after;
            var height = max(HeightAt(cameraHeight, view.y, distance), 0.0f);
            // The angle to the sun from there: up has turned with the ground.
            var position = vec3(0.0f, 6360.0f + cameraHeight, 0.0f) + view * distance;
            var arriving = Sunlight(height, dot(normalize(position), ub.ToSun));
            var density = DensityAt(height);
            var air = vec3(0.005802f, 0.013558f, 0.0331f) * density.x;
            var haze = vec3(0.048f) * density.y;
            var scattered = arriving * (air * airPhase + haze * hazePhase + (air + haze) * (scatteredAgain / (4.0f * pi)));
            var passed = exp(-Extinction(density) * step);
            light += through * scattered * step;
            through = through * passed;
        }

        if (ground > 0.0f)
        {
            var arriving = Sunlight(0.0f, ub.ToSun.y) * max(ub.ToSun.y, 0.0f);
            light += through * arriving * (groundAlbedo / pi);
        }

        textureStore(uFaces, id.xy, id.z, vec4(light * ub.Sunlight, 1.0f));
    }
}
