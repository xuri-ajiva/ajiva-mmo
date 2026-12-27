using System.Numerics;
using System.Text.Json.Nodes;
using Engine.Client.Renderer;
using Hexa.NET.ImGui;

namespace Engine.Editor.Documents;

/// <summary>
/// Edits a level's environment, or the part of one that a mood zone replaces. Each section is only in the file while
/// it is ticked, and a member that isn't set leaves the renderer's default, or what is around the zone.
/// </summary>
internal static class EnvironmentInspector
{
    private static readonly ResolvedEnvironment Defaults = ResolvedEnvironment.Default;

    private static readonly (string Key, string Label, Func<JsonObject, bool> Draw)[] Sections =
    [
        ("sun", "Sun", sun =>
            JsonFields.Slider(sun, "timeOfDay", "Time of day", Defaults.Sun.TimeOfDay, 0, 24, "%.1f h") |
            JsonFields.Slider(sun, "sunriseHeading", "Sunrise heading", Defaults.Sun.SunriseHeading, 0, 360, "%.0f°")),
        ("sky", "Sky", sky =>
            JsonFields.Checkbox(sky, "enabled", "Enabled", Defaults.SkyLight.Enabled) |
            JsonFields.Drag(sky, "brightness", "Brightness", Defaults.SkyLight.Brightness, 0.02f, 0, 10) |
            JsonFields.Slider(sky, "overcast", "Overcast", Defaults.SkyLight.Overcast, 0, 1, "%.2f")),
        ("fog", "Fog", fog =>
            JsonFields.Checkbox(fog, "enabled", "Enabled", Defaults.Fog.Enabled) |
            JsonFields.Drag(fog, "density", "Density", Defaults.Fog.Density, 0.001f, 0, 1) |
            JsonFields.Color(fog, "color", "Color", Defaults.Fog.Color ?? Vector3.One) |
            JsonFields.Drag(fog, "height", "Height", Defaults.Fog.Height, 0.1f, -1000, 1000) |
            JsonFields.Drag(fog, "falloff", "Falloff", Defaults.Fog.Falloff, 0.1f, 0.1f, 1000) |
            JsonFields.Drag(fog, "distance", "Distance", Defaults.Fog.Distance, 0.5f, 1, 1000) |
            JsonFields.Drag(fog, "startDistance", "Start distance", Defaults.Fog.StartDistance, 0.1f, 0, 1000) |
            JsonFields.Drag(fog, "fadeDistance", "Fade distance", Defaults.Fog.FadeDistance, 0.1f, 0, 1000) |
            JsonFields.Slider(fog, "anisotropy", "Anisotropy", Defaults.Fog.Anisotropy, -0.95f, 0.95f, "%.2f") |
            JsonFields.Drag(fog, "sunStrength", "Sun strength", Defaults.Fog.SunStrength, 0.02f, 0, 20) |
            JsonFields.Drag(fog, "lampStrength", "Lamp strength", Defaults.Fog.LampStrength, 0.02f, 0, 20) |
            JsonFields.Drag(fog, "skyStrength", "Sky strength", Defaults.Fog.SkyStrength, 0.02f, 0, 20) |
            JsonFields.Drag(fog, "beamSaturation", "Beam saturation", Defaults.Fog.BeamSaturation, 0.02f, 0, 5) |
            JsonFields.Slider(fog, "patchiness", "Patchiness", Defaults.Fog.Patchiness, 0, 1, "%.2f") |
            JsonFields.Drag(fog, "patchSize", "Patch size", Defaults.Fog.PatchSize, 0.1f, 0.5f, 500) |
            JsonFields.Vector(fog, "wind", "Wind", Defaults.Fog.Wind, 0.05f, -50, 50)),
        ("colorGrading", "Color grading", grading =>
            JsonFields.Drag(grading, "exposure", "Exposure", Defaults.ColorGrading.Exposure, 0.01f, 0, 20) |
            JsonFields.Slider(grading, "contrast", "Contrast", Defaults.ColorGrading.Contrast, 0.5f, 2, "%.2f") |
            JsonFields.Slider(grading, "saturation", "Saturation", Defaults.ColorGrading.Saturation, 0, 2, "%.2f") |
            JsonFields.Slider(grading, "temperature", "Temperature", Defaults.ColorGrading.Temperature, -1, 1, "%.2f") |
            JsonFields.Slider(grading, "tint", "Tint", Defaults.ColorGrading.Tint, -1, 1, "%.2f") |
            JsonFields.Slider(grading, "blackPoint", "Black point", Defaults.ColorGrading.BlackPoint, -0.2f, 0.2f, "%.3f") |
            JsonFields.Choice(grading, "toneMapper", "Tone mapper", Defaults.ColorGrading.ToneMapper)),
        ("cameraLook", "Lens and sensor", look =>
            JsonFields.Slider(look, "vignette", "Vignette", Defaults.CameraLook.Vignette, 0, 0.9f, "%.2f") |
            JsonFields.Slider(look, "fringe", "Color fringes", Defaults.CameraLook.Fringe, 0, 0.005f, "%.4f") |
            JsonFields.Slider(look, "sharpness", "Sharpness", Defaults.CameraLook.Sharpness, 0, 2, "%.2f") |
            JsonFields.Slider(look, "grain", "Grain", Defaults.CameraLook.Grain, 0, 0.2f, "%.3f") |
            JsonFields.Slider(look, "softness", "Soft edges", Defaults.CameraLook.Softness, 0, 1, "%.2f")),
        ("autoExposure", "Auto exposure", exposure =>
            JsonFields.Checkbox(exposure, "enabled", "Enabled", Defaults.AutoExposure.Enabled) |
            JsonFields.Slider(exposure, "strength", "Strength", Defaults.AutoExposure.Strength, 0, 1, "%.2f") |
            JsonFields.Drag(exposure, "compensation", "Compensation", Defaults.AutoExposure.Compensation, 0.02f, -8, 8) |
            JsonFields.Drag(exposure, "least", "Least", Defaults.AutoExposure.Least, 0.01f, 0.001f, 100) |
            JsonFields.Drag(exposure, "most", "Most", Defaults.AutoExposure.Most, 0.1f, 0.001f, 100)),
        ("bloom", "Bloom", bloom =>
            JsonFields.Checkbox(bloom, "enabled", "Enabled", Defaults.Bloom.Enabled) |
            JsonFields.Drag(bloom, "strength", "Strength", Defaults.Bloom.Strength, 0.005f, 0, 2) |
            JsonFields.Drag(bloom, "threshold", "Threshold", Defaults.Bloom.Threshold, 0.02f, 0, 20) |
            JsonFields.Drag(bloom, "knee", "Knee", Defaults.Bloom.Knee, 0.01f, 0, 5)),
        ("depthOfField", "Depth of field", lens =>
            JsonFields.Checkbox(lens, "enabled", "Enabled", true) |
            JsonFields.Drag(lens, "aperture", "Aperture", Defaults.DepthOfField.Aperture, 0.002f, 0, 2) |
            JsonFields.Drag(lens, "focusDistance", "Focus (m, 0 finds it)", Defaults.DepthOfField.FocusDistance, 0.02f, 0, 1000) |
            JsonFields.Drag(lens, "focusSeconds", "Seconds to focus", Defaults.DepthOfField.FocusSeconds, 0.01f, 0, 10) |
            JsonFields.Slider(lens, "mostBlur", "Widest blur", Defaults.DepthOfField.MostBlur, 0, 0.15f, "%.3f") |
            JsonFields.Choice(lens, "blur", "Blur", Defaults.DepthOfField.Blur)),
        ("indirectLighting", "Indirect lighting", indirect =>
            JsonFields.Checkbox(indirect, "enabled", "Enabled", Defaults.IndirectLighting.Enabled) |
            JsonFields.Drag(indirect, "radius", "Radius", Defaults.IndirectLighting.Radius, 0.05f, 0.1f, 50) |
            JsonFields.Drag(indirect, "aoStrength", "Occlusion strength", Defaults.IndirectLighting.AoStrength, 0.02f, 0, 5) |
            JsonFields.Drag(indirect, "indirectStrength", "Bounce strength", Defaults.IndirectLighting.IndirectStrength, 0.02f, 0, 10)),
        ("reflections", "Reflections of the screen", reflections =>
            JsonFields.Checkbox(reflections, "enabled", "Enabled", Defaults.Reflections.Enabled) |
            JsonFields.Slider(reflections, "maxRoughness", "Up to roughness", Defaults.Reflections.MaxRoughness, 0, 1, "%.2f") |
            JsonFields.Drag(reflections, "thickness", "Thickness", Defaults.Reflections.Thickness, 0.01f, 0.01f, 5)),
        ("rain", "Rain", rain =>
            JsonFields.Slider(rain, "strength", "Strength", Defaults.Rain.Strength, 0, 1, "%.2f")),
    ];

    /// <returns>Whether anything changed.</returns>
    public static bool Draw(JsonObject environment)
    {
        var changed = false;
        foreach (var (key, label, draw) in Sections)
        {
            ImGui.PushID(key);
            var section = environment[key] as JsonObject;
            var used = section is not null;
            if (ImGui.Checkbox(label, ref used))
            {
                if (used) environment[key] = section = [];
                else environment.Remove(key);
                changed = true;
            }

            if (used && section is not null)
            {
                ImGui.Indent();
                changed |= draw(section);
                ImGui.Unindent();
            }

            ImGui.PopID();
        }

        return changed;
    }
}
