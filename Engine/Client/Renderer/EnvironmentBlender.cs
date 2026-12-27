using System.Numerics;
using Engine.Common.Core.Assets;

namespace Engine.Client.Renderer;

/// <summary>Resolved per-frame environment settings produced from a level's base environment and active mood zones.</summary>
public readonly record struct ResolvedEnvironment(
    Sun Sun,
    SkyLight SkyLight,
    Fog Fog,
    ColorGrading ColorGrading,
    AutoExposure AutoExposure,
    Bloom Bloom,
    IndirectLighting IndirectLighting,
    Vector3 AmbientColor,
    Reflections Reflections,
    Rain Rain,
    DepthOfField DepthOfField,
    CameraLook CameraLook)
{
    public static ResolvedEnvironment Default { get; } = new(
        new Sun(), new SkyLight(), new Fog(), new ColorGrading(),
        new AutoExposure(), new Bloom(), new IndirectLighting(), Vector3.Zero, new Reflections(), new Rain(), new DepthOfField(), new CameraLook());
}

/// <summary>
/// Evaluates a level's base <see cref="LevelEnvironment"/> blended smoothly with any <see cref="LevelZone"/> volumes
/// containing the camera. Higher-priority zones blend on top of lower-priority ones using an inward C1 smoothstep
/// across each zone's <see cref="LevelZone.BlendDistance"/>.
/// </summary>
public static class EnvironmentBlender
{
    /// <summary>
    /// Weight in [0, 1] of an oriented box volume at <paramref name="worldPoint"/>: 0 outside the box, smoothly rising
    /// to 1 over <paramref name="blendDistance"/> metres inward from the box faces.
    /// </summary>
    public static f32 BoxWeight(Vector3 worldPoint, Vector3 center, Quaternion rotation, Vector3 size, f32 blendDistance)
    {
        var half = size * 0.5f;
        if (half.X <= 0f || half.Y <= 0f || half.Z <= 0f) return 0f;

        var local = Vector3.Transform(worldPoint - center, Quaternion.Conjugate(rotation));
        var margin = half - Vector3.Abs(local);
        var minMargin = MathF.Min(margin.X, MathF.Min(margin.Y, margin.Z));
        if (minMargin <= 0f) return 0f;
        if (blendDistance <= 0f) return 1f;

        var t = Math.Clamp(minMargin / blendDistance, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    public static ResolvedEnvironment ResolveBase(LevelEnvironment? env) =>
        env is null ? ResolvedEnvironment.Default : Blend(ResolvedEnvironment.Default, env, 1f);

    /// <summary>Evaluates base environment + all overlapping mood zones at <paramref name="cameraPosition"/>.</summary>
    public static ResolvedEnvironment Evaluate(
        LevelEnvironment? baseEnvironment,
        IReadOnlyList<LevelZone>? zones,
        Vector3 cameraPosition)
    {
        var result = ResolveBase(baseEnvironment);
        if (zones is null || zones.Count == 0) return result;

        Span<(i32 Index, i32 Priority, f32 Weight)> active = zones.Count <= 32
            ? stackalloc (i32, i32, f32)[zones.Count]
            : new (i32, i32, f32)[zones.Count];
        var count = 0;
        for (var i = 0; i < zones.Count; i++)
        {
            var z = zones[i];
            var w = BoxWeight(cameraPosition, z.Position, z.Rotation, z.Size, z.BlendDistance);
            if (w > 0f) active[count++] = (i, z.Priority, w);
        }

        if (count == 0) return result;

        // Insertion sort ascending by priority (stable for equal priorities) so higher-priority zones blend last.
        for (var i = 1; i < count; i++)
        {
            var key = active[i];
            var j = i - 1;
            while (j >= 0 && active[j].Priority > key.Priority)
            {
                active[j + 1] = active[j];
                j--;
            }

            active[j + 1] = key;
        }

        for (var i = 0; i < count; i++)
            result = Blend(result, zones[active[i].Index].Environment, active[i].Weight);

        return result;
    }

    public static ResolvedEnvironment Blend(in ResolvedEnvironment current, LevelEnvironment overlay, f32 w)
    {
        if (w <= 0f) return current;
        var sun = current.Sun;
        if (overlay.Sun is { } s)
        {
            sun = new Sun(
                Lerp(sun.TimeOfDay, s.TimeOfDay, w),
                LerpAngleDegrees(sun.SunriseHeading, s.SunriseHeading, w));
        }

        var sky = current.SkyLight;
        if (overlay.Sky is { } sk)
        {
            var targetBrightness = sk.Enabled == false ? 0f : sk.Brightness ?? sky.Brightness;
            var enabled = sk.Enabled is { } e ? (w >= 0.5f ? e : sky.Enabled) : sky.Enabled;
            sky = new SkyLight(enabled, Lerp(sky.Brightness, targetBrightness, w), Lerp(sky.Overcast, sk.Overcast, w));
        }

        var fog = current.Fog;
        if (overlay.Fog is { } f)
        {
            var baseDensity = fog.Enabled ? fog.Density : 0f;
            var targetEnabled = f.Enabled ?? true;
            var targetDensity = targetEnabled ? (f.Density ?? fog.Density) : 0f;
            var blendedDensity = Lerp(baseDensity, targetDensity, w);
            var baseColor = fog.Color ?? Vector3.One;
            fog = new Fog(
                Enabled: (fog.Enabled || targetEnabled) && blendedDensity > 1e-5f,
                Density: blendedDensity,
                Height: Lerp(fog.Height, f.Height, w),
                Falloff: Lerp(fog.Falloff, f.Falloff, w),
                Color: f.Color is { } fc ? Vector3.Lerp(baseColor, fc, w) : fog.Color,
                Anisotropy: Lerp(fog.Anisotropy, f.Anisotropy, w),
                Distance: Lerp(fog.Distance, f.Distance, w),
                SunStrength: Lerp(fog.SunStrength, f.SunStrength, w),
                LampStrength: Lerp(fog.LampStrength, f.LampStrength, w),
                SkyStrength: Lerp(fog.SkyStrength, f.SkyStrength, w),
                StartDistance: Lerp(fog.StartDistance, f.StartDistance, w),
                FadeDistance: Lerp(fog.FadeDistance, f.FadeDistance, w),
                TemporalBlend: Lerp(fog.TemporalBlend, f.TemporalBlend, w),
                BeamSaturation: Lerp(fog.BeamSaturation, f.BeamSaturation, w),
                Patchiness: Lerp(fog.Patchiness, f.Patchiness, w),
                PatchSize: Lerp(fog.PatchSize, f.PatchSize, w),
                Wind: f.Wind is { } wind ? Vector3.Lerp(fog.Wind, wind, w) : fog.Wind);
        }

        var grading = current.ColorGrading;
        if (overlay.ColorGrading is { } cg)
        {
            grading = new ColorGrading(
                Lerp(grading.Exposure, cg.Exposure, w),
                cg.ToneMapper is { } tm && w >= 0.5f ? (ToneMapper)(u32)tm : grading.ToneMapper,
                Lerp(grading.Contrast, cg.Contrast, w),
                Lerp(grading.Saturation, cg.Saturation, w),
                Lerp(grading.Temperature, cg.Temperature, w),
                Lerp(grading.Tint, cg.Tint, w),
                Lerp(grading.BlackPoint, cg.BlackPoint, w));
        }

        var autoExp = current.AutoExposure;
        if (overlay.AutoExposure is { } ae)
        {
            autoExp = new AutoExposure(
                Enabled: ae.Enabled is { } e ? (w >= 0.5f ? e : autoExp.Enabled) : autoExp.Enabled,
                Strength: Lerp(autoExp.Strength, ae.Strength, w),
                Compensation: Lerp(autoExp.Compensation, ae.Compensation, w),
                Least: Lerp(autoExp.Least, ae.Least, w),
                Most: Lerp(autoExp.Most, ae.Most, w),
                BrightenSeconds: Lerp(autoExp.BrightenSeconds, ae.BrightenSeconds, w),
                DarkenSeconds: Lerp(autoExp.DarkenSeconds, ae.DarkenSeconds, w));
        }

        var bloom = current.Bloom;
        if (overlay.Bloom is { } b)
        {
            var baseStrength = bloom.Enabled ? bloom.Strength : 0f;
            var targetEnabled = b.Enabled ?? bloom.Enabled;
            var targetStrength = targetEnabled ? (b.Strength ?? bloom.Strength) : 0f;
            var strength = Lerp(baseStrength, targetStrength, w);
            bloom = new Bloom(
                Enabled: (bloom.Enabled || targetEnabled) && strength > 1e-5f,
                Strength: strength,
                Threshold: Lerp(bloom.Threshold, b.Threshold, w),
                Knee: Lerp(bloom.Knee, b.Knee, w),
                Spread: Lerp(bloom.Spread, b.Spread, w),
                Levels: b.Levels is { } lv ? (i32)MathF.Round(Lerp(bloom.Levels, lv, w)) : bloom.Levels,
                Damping: Lerp(bloom.Damping, b.Damping, w));
        }

        var indirect = current.IndirectLighting;
        if (overlay.IndirectLighting is { } il)
        {
            indirect = new IndirectLighting(
                Enabled: il.Enabled is { } e ? (w >= 0.5f ? e : indirect.Enabled) : indirect.Enabled,
                Radius: Lerp(indirect.Radius, il.Radius, w),
                Thickness: Lerp(indirect.Thickness, il.Thickness, w),
                SliceCount: il.SliceCount is { } sc && w >= 0.5f ? sc : indirect.SliceCount,
                StepCount: il.StepCount is { } st && w >= 0.5f ? st : indirect.StepCount,
                AoStrength: Lerp(indirect.AoStrength, il.AoStrength, w),
                IndirectStrength: Lerp(indirect.IndirectStrength, il.IndirectStrength, w));
        }

        var ambient = overlay.AmbientColor is { } amb
            ? Vector3.Lerp(current.AmbientColor, amb, w)
            : current.AmbientColor;

        var reflections = current.Reflections;
        if (overlay.Reflections is { } r)
        {
            reflections = reflections with
            {
                Enabled = r.Enabled is { } e && w >= 0.5f ? e : reflections.Enabled,
                MaxRoughness = Lerp(reflections.MaxRoughness, r.MaxRoughness, w),
                Thickness = Lerp(reflections.Thickness, r.Thickness, w),
            };
        }

        var depthOfField = current.DepthOfField;
        if (overlay.DepthOfField is { } dof)
        {
            // Opening and closing the aperture fades it in and out.
            var targetEnabled = dof.Enabled ?? true;
            var aperture = Lerp(depthOfField.Enabled ? depthOfField.Aperture : 0f, targetEnabled ? dof.Aperture ?? depthOfField.Aperture : 0f, w);
            depthOfField = new DepthOfField(
                Enabled: (depthOfField.Enabled || targetEnabled) && aperture > 1e-5f,
                Aperture: aperture,
                // There is nothing between finding the focus and a given one.
                FocusDistance: dof.FocusDistance is { } focus && w >= 0.5f ? focus : depthOfField.FocusDistance,
                FocusSeconds: Lerp(depthOfField.FocusSeconds, dof.FocusSeconds, w),
                MostBlur: Lerp(depthOfField.MostBlur, dof.MostBlur, w),
                Blur: dof.Blur is { } blur && w >= 0.5f ? (DefocusBlur)(u8)blur : depthOfField.Blur);
        }

        var look = current.CameraLook;
        if (overlay.CameraLook is { } l)
        {
            look = new CameraLook(Lerp(look.Vignette, l.Vignette, w), Lerp(look.Fringe, l.Fringe, w),
                Lerp(look.Sharpness, l.Sharpness, w), Lerp(look.Grain, l.Grain, w),
                Lerp(look.Softness, l.Softness, w));
        }

        var rain = overlay.Rain is { } falling ? new Rain(Lerp(current.Rain.Strength, falling.Strength, w)) : current.Rain;
        return new ResolvedEnvironment(sun, sky, fog, grading, autoExp, bloom, indirect, ambient, reflections, rain, depthOfField, look);
    }

    private static f32 Lerp(f32 a, f32? b, f32 w) => b is { } target ? a + (target - a) * w : a;

    private static f32 LerpAngleDegrees(f32 a, f32? b, f32 w)
    {
        if (b is not { } target) return a;
        var delta = (target - a) % 360f;
        if (delta > 180f) delta -= 360f;
        else if (delta < -180f) delta += 360f;
        return a + delta * w;
    }
}
