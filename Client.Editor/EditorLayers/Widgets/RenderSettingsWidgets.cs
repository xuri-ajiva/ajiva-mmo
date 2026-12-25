using System.Numerics;
using Client.Renderer;
using Client.Renderer.Profiling;
using Client.Renderer.Renderers;
using Client.Renderer.Shadows;
using Client.Renderer.Resources;
using Hexa.NET.ImGui;
using WebGpuSharp;

namespace Client.Editor.EditorLayers.Widgets;

/// <summary>
/// One window for the renderer's techniques, in the order the frame runs them: each section has its switch, its
/// parameters and its GPU time, so a change can be judged on screen and in milliseconds at once. GPU times need the
/// device's timestamp queries (requested as an optional feature by the editor) and are measured only while the window
/// is open.
/// </summary>
public sealed class RenderSettingsWidgets(
    Instanced3dDeferredRenderer renderer,
    ResourceManager loader,
    ILogger<RenderSettingsWidgets> logger) : IEditorWidget, IDisposable
{
    private static readonly Vector4 Muted = new(.6f, .6f, .6f, 1f);
    private static readonly u32[] MapSizes = [1024, 2048, 4096];
    private static readonly string[] MapSizeLabels = ["1024", "2048", "4096"];
    private static readonly string[] SurfaceViewLabels = ["Shading", "Level of detail", "Meshlet", "Triangle", "Loaded detail"];

    // How much each new reading moves a displayed time; low enough that the numbers can be read.
    private const double Smoothing = 0.1;

    // A pass that no longer runs decays towards zero and drops out below this many milliseconds.
    private const double Negligible = 0.005;

    private readonly Dictionary<string, double> _milliseconds = [];
    private (double InPasses, double Frame)? _frame;
    private bool _windowOpen = true;
    private bool _measure = true;
    private GpuTimer? _timer;

    public void Render()
    {
        UpdateTimer(_windowOpen && _measure);
        renderer.CountMeshlets = _windowOpen;
        renderer.ReadExposure = _windowOpen;
        if (!_windowOpen) return;

        // End must follow every Begin, also when Begin returns false (collapsed, or a hidden dock tab).
        if (ImGui.Begin("Render Settings", ref _windowOpen))
            RenderContent(active: true);

        ImGui.End();
    }

    internal void SetActive(bool active)
    {
        UpdateTimer(active && _measure);
        renderer.CountMeshlets = active;
        renderer.ReadExposure = active;
    }

    internal void RenderContent(bool active)
    {
        SetActive(active);
        RenderMeasurement();
        ImGui.Separator();
        RenderGeometry();
        RenderPathSettings();
        RenderSun();
        RenderSunShadows();
        RenderLights();
        RenderSky();
        RenderFog();
        RenderIndirectLight();
        RenderReflections();
        RenderTransparency();
        RenderGizmos();
        RenderDepthOfField();
        RenderBloom();
        RenderAutoExposure();
        RenderColorGrading();
        RenderCameraLook();
        RenderAllPasses();
    }

    public void RenderMenu()
    {
        if (ImGui.BeginMenu("Rendering"))
        {
            ImGui.MenuItem("Render Settings", string.Empty, ref _windowOpen);
            ImGui.EndMenu();
        }
    }

    private void RenderMeasurement()
    {
        var supported = loader.Gpu.Device.HasFeature(FeatureName.TimestampQuery);
        ImGui.BeginDisabled(!supported);
        ImGui.Checkbox("Measure GPU time", ref _measure);
        ImGui.EndDisabled();
        if (!supported)
        {
            ImGui.SameLine();
            ImGui.TextColored(Muted, "(the device has no timestamp queries)");
            return;
        }

        if (_frame is not var (inPasses, frame)) return;
        ImGui.SameLine();
        ImGui.Text($"Passes {inPasses:F2} ms, frame {frame:F2} ms");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("GPU time, smoothed. The frame runs from the first pass to the compositor; what it takes " +
                             "longer than the passes is mostly the GPU waiting for the CPU.");
    }

    private void RenderPathSettings()
    {
        var (name, about, passes) = renderer.RenderPath switch
        {
            RenderPath.VisibilityBuffer => ("Visibility buffer",
                "Draws only which triangle is visible, multisampled, then shades each visible surface once per pixel.",
                (string[])[RenderPassNames.LightCulling, RenderPassNames.Visibility, RenderPassNames.VisibilityResolve,
                    RenderPassNames.SurfaceSorting, RenderPassNames.MaterialShading, RenderPassNames.IndirectComposite]),
            RenderPath.ForwardPlus => ("Forward+",
                "Clustered lights (16x9x24), depth and normal prepass, 4x MSAA, alpha to coverage, specular AA.",
                [RenderPassNames.LightCulling, RenderPassNames.ForwardPrepass, RenderPassNames.ForwardLit]),
            _ => ("Deferred", "G-buffer, then one full-screen lighting pass; kept for comparison.",
                [RenderPassNames.GBuffer, RenderPassNames.DeferredLighting]),
        };
        if (!Section(name, "path", Time(passes))) return;

        if (ImGui.RadioButton("Visibility buffer", renderer.RenderPath == RenderPath.VisibilityBuffer))
            renderer.RenderPath = RenderPath.VisibilityBuffer;
        ImGui.SameLine();
        if (ImGui.RadioButton("Forward+", renderer.RenderPath == RenderPath.ForwardPlus))
            renderer.RenderPath = RenderPath.ForwardPlus;
        ImGui.SameLine();
        if (ImGui.RadioButton("Deferred", renderer.RenderPath == RenderPath.Deferred))
            renderer.RenderPath = RenderPath.Deferred;
        ImGui.TextColored(Muted, about);
        if (renderer.RenderPath == RenderPath.VisibilityBuffer)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.Text("Samples per pixel");
            foreach (var (label, sampling) in (ReadOnlySpan<(string, EdgeSampling)>)
                     [("Automatic", EdgeSampling.Automatic), ("4", EdgeSampling.Normal), ("16", EdgeSampling.Fine)])
            {
                ImGui.SameLine();
                if (ImGui.RadioButton(label, renderer.EdgeSampling == sampling)) renderer.EdgeSampling = sampling;
            }

            if (ImGui.IsItemHovered()) ImGui.SetTooltip("16 shows single hairs without dots. Automatic uses it while hair is in view.");
            ImGui.TextColored(Muted, renderer.HasFineEdges ? "Now 16" : "Now 4");
        }

        PassTimes(passes);
    }

    private void RenderGeometry()
    {
        if (!Section("Geometry", "geometry", Time(RenderPassNames.GeometryCulling, RenderPassNames.DepthPyramid))) return;

        var occlusion = renderer.OcclusionCulling;
        if (ImGui.Checkbox("Occlusion culling", ref occlusion)) renderer.OcclusionCulling = occlusion;
        Tooltip("Leaves out what is hidden behind something nearer. The picture is the same either way.");
        var detail = renderer.MeshDetail;
        var pixels = detail.PixelError;
        if (ImGui.SliderFloat("Mesh error (pixels)", ref pixels, 0f, 20f, "%.2f", ImGuiSliderFlags.Logarithmic))
            renderer.MeshDetail = detail with { PixelError = pixels };
        Tooltip("How far coarser meshes may be off in the picture. 0 draws every mesh in full.");
        var texels = detail.ShadowTexelError;
        if (ImGui.SliderFloat("Shadow mesh error (texels)", ref texels, 0f, 20f, "%.2f", ImGuiSliderFlags.Logarithmic))
            renderer.MeshDetail = detail with { ShadowTexelError = texels };
        Tooltip("The same in shadow maps and reflection probes.");
        var view = (i32)renderer.SurfaceView;
        if (ImGui.Combo("Color by", ref view, SurfaceViewLabels, SurfaceViewLabels.Length))
            renderer.SurfaceView = (SurfaceView)view;
        Tooltip(renderer.SurfaceView == SurfaceView.Loaded
            ? "Green has all that shows, yellow to red lacks detail, blue has more than would show."
            : "Levels go from red for the original over green to violet for the coarsest.");
        PassTimes(RenderPassNames.GeometryCulling, RenderPassNames.DepthPyramid);
        var (kept, culled) = renderer.CameraDraws;
        ImGui.TextColored(Muted, $"  Meshes: {kept}, {culled} outside the view");
        if (renderer.CameraMeshlets is not { } counts) return;
        ImGui.TextColored(Muted, $"  Meshlets: {counts.Meshlets:N0} of {counts.AllMeshlets:N0}");
        ImGui.TextColored(Muted, $"  Triangles: {counts.Triangles:N0} of {counts.AllTriangles:N0}");
    }

    private void RenderSun()
    {
        if (!Section("Sun", "sun", null)) return;

        var sun = renderer.Sun;
        var time = sun.TimeOfDay;
        var minutes = (i32)MathF.Round(time * 60);
        if (ImGui.SliderFloat("Time of day", ref time, Sun.Sunrise, Sun.Sunset, $"{minutes / 60}:{minutes % 60:00}"))
            sun = sun with { TimeOfDay = time };
        Tooltip("From sunrise to sunset. The shadow maps are drawn again for every frame the sun moves.");
        if (ImGui.Button(renderer.SunMoves ? "Pause##sun" : "Play##sun")) renderer.SunMoves = !renderer.SunMoves;
        ImGui.SameLine();
        var minutesPerSecond = renderer.SunSpeed * 60;
        if (ImGui.SliderFloat("Speed", ref minutesPerSecond, 1f, 240f, "%.0f min/s", ImGuiSliderFlags.Logarithmic))
            renderer.SunSpeed = minutesPerSecond / 60;
        Tooltip("Minutes of the day that pass per second. Nights are skipped: after sunset comes sunrise.");
        var heading = sun.SunriseHeading;
        if (ImGui.SliderFloat("Sunrise direction", ref heading, -180f, 180f, "%.0f deg"))
            sun = sun with { SunriseHeading = heading };
        Tooltip("Where the sun comes up, around the up axis: 0 is +X, 90 is +Z.");
        if (ImGui.Button("Reset##sun")) sun = new Sun();
        if (!ReferenceEquals(sun, renderer.Sun)) renderer.Sun = sun;
        ImGui.TextColored(Muted, "The sky follows it.");
    }

    private static readonly i32[] ShadowedLights = [0, 16, 42, 84, 168, 336];
    private static readonly string[] ShadowedLightLabels = ["Off", "16", "42", "84", "168 (150 MB)", "336 (300 MB)"];

    private void RenderLights()
    {
        if (!Section("Lights", "lights", Time(RenderPassNames.LightCulling, RenderPassNames.LightShadows))) return;

        if (ImGui.Button(renderer.LightsMove ? "Pause##lights" : "Play##lights")) renderer.LightsMove = !renderer.LightsMove;
        Tooltip("Holds the moving lights where they are.");
        var extra = renderer.ExtraLights;
        if (ImGui.SliderInt("Extra lights", ref extra, 0, 4096, "%d", ImGuiSliderFlags.Logarithmic)) renderer.ExtraLights = extra;
        Tooltip("Strewn over the level; every eighth one moves.");

        var available = renderer.RenderPath != RenderPath.Deferred;
        ImGui.BeginDisabled(!available);
        var settings = renderer.LightShadows;
        var count = settings.Enabled ? Array.IndexOf(ShadowedLights, settings.Lights) : 0;
        if (ImGui.Combo("Lights with shadows", ref count, ShadowedLightLabels, ShadowedLightLabels.Length))
            settings = settings with { Enabled = count > 0, Lights = ShadowedLights[count] };
        Tooltip("The lights that look largest get a shadow map; they stay dark until it is drawn. The others shine through walls.");
        var maps = settings.MapsPerFrame;
        if (ImGui.SliderInt("Shadow maps per frame", ref maps, 1, 32)) settings = settings with { MapsPerFrame = maps };
        Tooltip("The most drawn in one frame. When more lights move, their shadows take turns and follow in steps.");
        var hold = settings.HoldSeconds;
        if (ImGui.SliderFloat("Hold shadows (s)", ref hold, 0f, 10f)) settings = settings with { HoldSeconds = hold };
        Tooltip("How long a light in view at least keeps its shadow, or goes without after losing it.");
        if (settings != renderer.LightShadows) renderer.LightShadows = settings;
        ImGui.EndDisabled();
        var (drawn, waiting) = renderer.LightShadowMaps;
        ImGui.TextColored(Muted, available ? $"  Maps: {drawn} drawn, {waiting} waiting" : "Not with deferred.");
    }

    private void RenderSunShadows()
    {
        var settings = renderer.SunShadows;
        var available = renderer.RenderPath != RenderPath.Deferred;
        var on = settings.Enabled && available;
        if (!Section(on ? "Sun shadows" : "Sun shadows (off)", "shadows",
                on && _frame is not null ? Time(RenderPassNames.SunShadows) ?? 0 : null)) return;

        ImGui.BeginDisabled(!available);
        var enabled = settings.Enabled;
        if (ImGui.Checkbox("Enabled##shadows", ref enabled)) settings = settings with { Enabled = enabled };
        var cascades = (i32)settings.CascadeCount;
        if (ImGui.SliderInt("Cascades", ref cascades, 1, ShadowCascades.MaxCount))
            settings = settings with { CascadeCount = (u32)cascades };
        Tooltip("Each cascade draws the scene once more.");
        var distance = settings.MaxDistance;
        if (ImGui.DragFloat("Distance (m)", ref distance, 0.5f, 5f, 500f))
            settings = settings with { MaxDistance = distance };
        var lambda = settings.SplitLambda;
        if (ImGui.SliderFloat("Split", ref lambda, 0f, 1f))
            settings = settings with { SplitLambda = lambda };
        Tooltip("0 spaces the cascades evenly, 1 logarithmically (sharper close to the camera).");
        var sizeIndex = Array.IndexOf(MapSizes, settings.MapSize);
        if (ImGui.Combo("Map size", ref sizeIndex, MapSizeLabels, MapSizeLabels.Length))
            settings = settings with { MapSize = MapSizes[sizeIndex] };
        var depthBias = settings.DepthBias;
        if (ImGui.DragFloat("Depth bias (texels)", ref depthBias, 0.05f, 0f, 10f))
            settings = settings with { DepthBias = depthBias };
        var normalOffset = settings.NormalOffset;
        if (ImGui.DragFloat("Normal offset (texels)", ref normalOffset, 0.05f, 0f, 10f))
            settings = settings with { NormalOffset = normalOffset };
        Tooltip("Raise both if lit surfaces show stripes (acne); lower them if shadows come loose from their casters.");
        var filter = (i32)settings.FilterRadius;
        if (ImGui.SliderInt("Least blur (texels)", ref filter, 0, 4))
            settings = settings with { FilterRadius = (u32)filter };
        var sunAngle = settings.SunAngle;
        if (ImGui.SliderFloat("Sun width (degrees)", ref sunAngle, 0f, 5f))
            settings = settings with { SunAngle = sunAngle };
        Tooltip("Softens edges with the distance to what casts them. The real sun is 0.53 wide; 0 turns it off.");
        var colored = settings.ColoredGlass;
        if (ImGui.Checkbox("Colored light through glass", ref colored))
            settings = settings with { ColoredGlass = colored };
        Tooltip("Transparent meshes tint the sunlight behind them. Off, they let all of it through.");
        var blend = settings.BlendFraction;
        if (ImGui.SliderFloat("Cascade blend", ref blend, 0f, 0.5f))
            settings = settings with { BlendFraction = blend };
        var margin = settings.CacheMargin;
        if (ImGui.SliderFloat("Cache margin", ref margin, 0f, 0.5f))
            settings = settings with { CacheMargin = margin };
        Tooltip("Extra size per cascade: how far the camera can move before a cascade's cached map is redrawn.");
        var redraws = (i32)Math.Clamp(settings.MaxRedrawsPerFrame, 1u, (u32)ShadowCascades.MaxCount);
        if (ImGui.SliderInt("Redraws per frame", ref redraws, 1, ShadowCascades.MaxCount))
            settings = settings with { MaxRedrawsPerFrame = (u32)redraws };
        Tooltip("At most this many cached cascades redraw in one frame when moving; deferred ones take turns next frame.");
        ImGui.EndDisabled();

        var stats = renderer.SunShadowStats;
        for (var i = 0; i < stats.Length; i++)
            ImGui.TextColored(Muted, stats[i].Rendered || stats[i].Draws > 0
                ? $"  Cascade {i}: {stats[i].Draws} draws, {stats[i].Culled} culled{(stats[i].Rendered ? "" : " (static cached)")}"
                : $"  Cascade {i}: cached");

        if (!ReferenceEquals(settings, renderer.SunShadows)) renderer.SunShadows = settings;
        ImGui.TextColored(Muted, available
            ? "Stable cascaded shadow maps for the first directional light, soft by distance."
            : "Not with deferred.");
    }

    private void RenderSky()
    {
        if (!Section("Sky", "sky", Time(RenderPassNames.Sky))) return;

        var settings = renderer.SkyLight;
        var enabled = settings.Enabled;
        if (ImGui.Checkbox("Enabled##sky", ref enabled)) settings = settings with { Enabled = enabled };
        var brightness = settings.Brightness;
        if (ImGui.SliderFloat("Brightness", ref brightness, 0f, 4f)) settings = settings with { Brightness = brightness };
        Tooltip("Scales the background, the light from the sky and what surfaces reflect of it. 1 fits the sun.");
        var overcast = settings.Overcast;
        if (ImGui.SliderFloat("Overcast", ref overcast, 0f, 1f)) settings = settings with { Overcast = overcast };
        Tooltip("How much of the sky clouds cover. At 1 it is evenly grey and the sun gives no direct light.");
        if (settings != renderer.SkyLight) renderer.SkyLight = settings;

        var ambient = renderer.AmbientColor;
        if (ImGui.ColorEdit3("Extra light", ref ambient, ImGuiColorEditFlags.Float | ImGuiColorEditFlags.Hdr))
            renderer.AmbientColor = Vector3.Max(ambient, Vector3.Zero);
        Tooltip("Linear light from every direction alike, on top of the sky's.");
        ImGui.TextColored(Muted, "The sky for where the sun stands; calculated again only when that changes.");
    }

    private void RenderFog()
    {
        var settings = renderer.Fog;
        if (!Section(settings.Enabled ? "Fog" : "Fog (off)", "fog", settings.Enabled ? Time(RenderPassNames.Fog) : null)) return;

        var enabled = settings.Enabled;
        if (ImGui.Checkbox("Enabled##fog", ref enabled)) settings = settings with { Enabled = enabled };
        var density = settings.Density;
        if (ImGui.SliderFloat("Density##fog", ref density, 0.0005f, 1f, "%.4f", ImGuiSliderFlags.Logarithmic))
            settings = settings with { Density = density };
        Tooltip("How much of the light it takes per metre. At 0.02 a third is left after 50 m.");
        var height = settings.Height;
        if (ImGui.DragFloat("Height (m)##fog", ref height, 0.1f)) settings = settings with { Height = height };
        Tooltip("Where it is as dense as set above. Higher up it thins out, below it gets thicker.");
        var falloff = settings.Falloff;
        if (ImGui.SliderFloat("Falloff (m)##fog", ref falloff, 0.2f, 1000f, "%.1f", ImGuiSliderFlags.Logarithmic))
            settings = settings with { Falloff = falloff };
        Tooltip("How many metres further up only a third of it is left. Small: mist on the ground. Large: haze everywhere.");
        var color = settings.Color ?? Vector3.One;
        if (ImGui.ColorEdit3("Color##fog", ref color, ImGuiColorEditFlags.Float)) settings = settings with { Color = color };
        Tooltip("What of the light it scatters on. Dark colors swallow light like smoke.");
        var anisotropy = settings.Anisotropy;
        if (ImGui.SliderFloat("Glow towards light##fog", ref anisotropy, -0.9f, 0.9f))
            settings = settings with { Anisotropy = anisotropy };
        Tooltip("High: bright when looking towards the sun or a lamp. 0: alike from all sides.");
        var distance = settings.Distance;
        if (ImGui.SliderFloat("Beams up to (m)##fog", ref distance, 10f, 400f, "%.0f", ImGuiSliderFlags.Logarithmic))
            settings = settings with { Distance = distance };
        Tooltip("How far away beams and lamps show in it. The shorter, the finer they are.");
        var start = settings.StartDistance;
        if (ImGui.DragFloat("Start (m)##fog", ref start, 0.2f, 0f, 400f, "%.1f"))
            settings = settings with { StartDistance = Math.Max(start, 0f) };
        Tooltip("How far from the camera the air stays clear before fog begins.");
        var fade = settings.FadeDistance;
        if (ImGui.DragFloat("Fade in (m)##fog", ref fade, 0.2f, 0f, 400f, "%.1f"))
            settings = settings with { FadeDistance = Math.Max(fade, 0f) };
        Tooltip("How many metres past Start the fog takes to reach full density; 0 starts at full density right away.");
        var temporal = settings.TemporalBlend;
        if (ImGui.SliderFloat("Temporal blend##fog", ref temporal, 0f, 0.95f))
            settings = settings with { TemporalBlend = temporal };
        Tooltip("Reuses the previous frame's fog grid to smooth beams and distant lights without blurring geometry. 0 turns it off.");
        var (sun, lamps, sky) = (settings.SunStrength, settings.LampStrength, settings.SkyStrength);
        if (ImGui.SliderFloat("Sun##fog", ref sun, 0f, 10f)) settings = settings with { SunStrength = sun };
        var beamSaturation = settings.BeamSaturation;
        if (ImGui.SliderFloat("Beam saturation##fog", ref beamSaturation, 0f, 3f))
            settings = settings with { BeamSaturation = beamSaturation };
        Tooltip("Pushes the color saturation of sun beams through stained glass. 1 is physically based.");
        if (ImGui.SliderFloat("Lamps##fog", ref lamps, 0f, 10f)) settings = settings with { LampStrength = lamps };
        if (ImGui.SliderFloat("Sky##fog", ref sky, 0f, 4f)) settings = settings with { SkyStrength = sky };
        Tooltip("How much of each light shows in the fog. 1 is physically based, but rooms get the sky's light too, so there less looks better.");
        var (patchiness, patchSize, wind) = (settings.Patchiness, settings.PatchSize, settings.Wind);
        if (ImGui.SliderFloat("Patchiness##fog", ref patchiness, 0f, 1f)) settings = settings with { Patchiness = patchiness };
        Tooltip("0 hangs evenly in the air, 1 is banks with clear air between them.");
        if (ImGui.SliderFloat("Patch size (m)##fog", ref patchSize, 0.5f, 100f, "%.1f", ImGuiSliderFlags.Logarithmic))
            settings = settings with { PatchSize = patchSize };
        if (ImGui.DragFloat3("Wind (m/s)##fog", ref wind, 0.05f)) settings = settings with { Wind = wind };
        Tooltip("Carries the banks along.");
        if (settings != renderer.Fog) renderer.Fog = settings;
    }

    private void RenderIndirectLight()
    {
        var settings = renderer.IndirectLighting;
        var available = renderer.RenderPath != RenderPath.Deferred;
        var time = settings.Enabled && available ? Time(RenderPassNames.IndirectLight) : null;
        var title = settings.Enabled && available ? "Indirect light" : "Indirect light (off)";
        if (!Section(title, "indirect", time)) return;

        ImGui.BeginDisabled(!available);
        var enabled = settings.Enabled;
        if (ImGui.Checkbox("Enabled##indirect", ref enabled)) settings = settings with { Enabled = enabled };
        var aoStrength = settings.AoStrength;
        if (ImGui.SliderFloat("AO strength", ref aoStrength, 0f, 4f))
            settings = settings with { AoStrength = aoStrength };
        Tooltip("0 removes the occlusion, 1 is physically based, higher darkens corners further. Applies to the sky's and extra light.");
        var indirectStrength = settings.IndirectStrength;
        if (ImGui.SliderFloat("Indirect strength", ref indirectStrength, 0f, 4f))
            settings = settings with { IndirectStrength = indirectStrength };
        Tooltip("Scales the light bounced off nearby surfaces; 1 is physically based.");
        var radius = settings.Radius;
        if (ImGui.DragFloat("Radius (m)", ref radius, 0.05f, 0.1f, 10f)) settings = settings with { Radius = radius };
        Tooltip("How far from a pixel occluders and light sources are searched.");
        var thickness = settings.Thickness;
        if (ImGui.DragFloat("Thickness (m)", ref thickness, 0.01f, 0.01f, 5f))
            settings = settings with { Thickness = thickness };
        Tooltip("How deep every visible surface is assumed to be; light passes behind that. Larger darkens more.");
        var slices = (i32)settings.SliceCount;
        if (ImGui.SliderInt("Slices", ref slices, 1, 4)) settings = settings with { SliceCount = (u32)slices };
        var steps = (i32)settings.StepCount;
        if (ImGui.SliderInt("Steps", ref steps, 1, 16)) settings = settings with { StepCount = (u32)steps };
        Tooltip("Depth samples per direction and side. Cost grows with slices times steps.");
        ImGui.EndDisabled();

        if (!ReferenceEquals(settings, renderer.IndirectLighting)) renderer.IndirectLighting = settings;
        ImGui.TextColored(Muted, available
            ? "Visibility bitmask: ambient occlusion and one bounce of light from the last frame, half resolution."
            : "Not with deferred.");
    }

    private void RenderReflections()
    {
        var settings = renderer.Reflections;
        var available = renderer.RenderPath != RenderPath.Deferred;
        var on = settings.Enabled && available;
        if (!Section(on ? "Reflections" : "Reflections (off)", "reflections", on ? Time(RenderPassNames.Reflections) : null)) return;

        ImGui.BeginDisabled(!available);
        var enabled = settings.Enabled;
        if (ImGui.Checkbox("Enabled##reflections", ref enabled)) settings = settings with { Enabled = enabled };
        var maxRoughness = settings.MaxRoughness;
        if (ImGui.SliderFloat("Up to roughness##reflections", ref maxRoughness, 0f, 1f))
            settings = settings with { MaxRoughness = maxRoughness };
        Tooltip("Rougher surfaces mirror only probes and the sky.");
        var thickness = settings.Thickness;
        if (ImGui.DragFloat("Thickness (m)##reflections", ref thickness, 0.01f, 0.01f, 5f))
            settings = settings with { Thickness = thickness };
        Tooltip("How deep everything on the screen is assumed to be; rays pass behind that.");
        var frames = (i32)settings.Frames;
        if (ImGui.SliderInt("Frames##reflections", ref frames, 1, 64)) settings = settings with { Frames = (u32)frames };
        Tooltip("How many frames are averaged: more is calmer, but slower to follow what changes.");
        ImGui.EndDisabled();

        if (!ReferenceEquals(settings, renderer.Reflections)) renderer.Reflections = settings;
        ImGui.TextColored(Muted, available
            ? "Rays through the depth buffer, one per pixel and frame; probes and the sky where they meet nothing."
            : "Not with deferred.");
    }

    private void RenderTransparency()
    {
        if (!Section("Transparency", "transparent", Time(RenderPassNames.Transparent))) return;
        ImGui.TextColored(Muted, "Weighted blended order-independent transparency, lit like opaque meshes. No settings yet.");
    }

    private void RenderGizmos()
    {
        if (!Section("Gizmos", "gizmos", Time(RenderPassNames.Gizmos))) return;
        ImGui.DragFloat("Line width (px)", ref renderer.GizmoUniform.GizmoPixelSize, 0.1f, 0, 100);
    }

    private void RenderDepthOfField()
    {
        var settings = renderer.DepthOfField;
        if (!Section(settings.Enabled ? "Depth of field" : "Depth of field (off)", "depthoffield",
                settings.Enabled ? Time(RenderPassNames.DepthOfField) : null)) return;

        var enabled = settings.Enabled;
        if (ImGui.Checkbox("Enabled##depthoffield", ref enabled)) settings = settings with { Enabled = enabled };
        var aperture = settings.Aperture;
        if (ImGui.SliderFloat("Aperture##depthoffield", ref aperture, 0f, 2f, "%.3f", ImGuiSliderFlags.Logarithmic))
            settings = settings with { Aperture = aperture };
        Tooltip("The width of a point far away as a share of the picture's height, times the focus distance.");
        var focus = settings.FocusDistance;
        if (ImGui.DragFloat("Focus (m)##depthoffield", ref focus, 0.02f, 0f, 1000f)) settings = settings with { FocusDistance = focus };
        Tooltip("0 focuses on what is in the middle of the picture.");
        var most = settings.MostBlur;
        if (ImGui.SliderFloat("Widest blur##depthoffield", ref most, 0f, 0.15f)) settings = settings with { MostBlur = most };
        Tooltip("As a share of the picture's height.");
        foreach (var blur in Enum.GetValues<DefocusBlur>())
        {
            if (blur != DefocusBlur.Soft) ImGui.SameLine();
            if (ImGui.RadioButton($"{blur}##depthoffield", settings.Blur == blur)) settings = settings with { Blur = blur };
        }

        if (settings != renderer.DepthOfField) renderer.DepthOfField = settings;
    }

    private void RenderBloom()
    {
        var settings = renderer.Bloom;
        if (!Section(settings.Enabled ? "Bloom" : "Bloom (off)", "bloom",
                settings.Enabled ? Time(RenderPassNames.Bloom) : null)) return;

        var enabled = settings.Enabled;
        if (ImGui.Checkbox("Enabled##bloom", ref enabled)) settings = settings with { Enabled = enabled };
        var strength = settings.Strength;
        if (ImGui.SliderFloat("Strength##bloom", ref strength, 0f, 2f, "%.3f", ImGuiSliderFlags.Logarithmic))
            settings = settings with { Strength = strength };
        Tooltip("How strongly the thresholded glow is added onto the scene without blurring dark surfaces.");
        var threshold = settings.Threshold;
        if (ImGui.SliderFloat("Threshold##bloom", ref threshold, 0f, 8f))
            settings = settings with { Threshold = threshold };
        Tooltip("Linear brightness above which pixels glow. 1 keeps normal surfaces sharp and blooms HDR highlights; 0 blurs everything.");
        var knee = settings.Knee;
        if (ImGui.SliderFloat("Soft knee##bloom", ref knee, 0f, 1f))
            settings = settings with { Knee = knee };
        Tooltip("Soft transition width around the threshold. 0 is a sharp cutoff, 0.5 ramps in smoothly.");
        var spread = settings.Spread;
        if (ImGui.SliderFloat("Spread##bloom", ref spread, 0f, 1f)) settings = settings with { Spread = spread };
        Tooltip("Low: a tight glow. High: a wide haze.");
        var levels = settings.Levels;
        if (ImGui.SliderInt("Levels##bloom", ref levels, 1, 8)) settings = settings with { Levels = levels };
        Tooltip("How far the glow reaches at 720p; scales automatically with viewport height.");
        var damping = settings.Damping;
        if (ImGui.SliderFloat("Firefly damping##bloom", ref damping, 0f, 4f)) settings = settings with { Damping = damping };
        Tooltip("Suppresses single-pixel specular fireflies when the camera moves. 0 preserves full highlight brightness.");
        if (settings != renderer.Bloom) renderer.Bloom = settings;
    }

    private void RenderAutoExposure()
    {
        var settings = renderer.AutoExposure;
        if (!Section(settings.Enabled ? "Auto exposure" : "Auto exposure (off)", "autoexposure",
                settings.Enabled ? Time(RenderPassNames.Exposure) : null)) return;

        var enabled = settings.Enabled;
        if (ImGui.Checkbox("Enabled##autoexposure", ref enabled)) settings = settings with { Enabled = enabled };
        if (renderer.CurrentExposure is { } now)
            ImGui.Text(settings.Enabled
                ? $"Exposure {now.Exposure:F2}, going to {now.Target:F2}; average light {now.Luminance:G2}"
                : $"Exposure {now.Exposure:F2}");
        ImGui.BeginDisabled(!settings.Enabled);
        var strength = settings.Strength;
        if (ImGui.SliderFloat("Strength##autoexposure", ref strength, 0f, 1f)) settings = settings with { Strength = strength };
        Tooltip("1 makes every scene equally bright, so night looks like day. 0 leaves the exposure below as it is.");
        var compensation = settings.Compensation;
        if (ImGui.SliderFloat("Brighter (stops)", ref compensation, -4f, 4f))
            settings = settings with { Compensation = compensation };
        Tooltip("Each stop doubles the brightness.");
        var (least, most) = (settings.Least, settings.Most);
        if (ImGui.DragFloatRange2("Limits", ref least, ref most, 0.02f, 0.01f, 64f))
            settings = settings with { Least = least, Most = most };
        Tooltip("The exposures it may choose. A higher limit lets you see further into the dark.");
        var (brighten, darken) = (settings.BrightenSeconds, settings.DarkenSeconds);
        if (ImGui.SliderFloat("Into the dark (s)", ref brighten, 0f, 10f)) settings = settings with { BrightenSeconds = brighten };
        if (ImGui.SliderFloat("Into the light (s)", ref darken, 0f, 10f)) settings = settings with { DarkenSeconds = darken };
        Tooltip("How long getting used to it takes.");
        ImGui.EndDisabled();
        if (settings != renderer.AutoExposure) renderer.AutoExposure = settings;
    }

    private void RenderColorGrading()
    {
        if (!Section("Color grading", "grading", Time(RenderPassNames.Compositor))) return;

        var grading = renderer.ColorGrading;
        var exposure = grading.Exposure;
        if (ImGui.DragFloat("Exposure", ref exposure, 0.01f, 0.01f, 16f))
            renderer.ColorGrading = grading with { Exposure = exposure };
        Tooltip("With auto exposure, where that starts from.");
        var contrast = grading.Contrast;
        if (ImGui.SliderFloat("Contrast", ref contrast, 0.5f, 2f))
            renderer.ColorGrading = renderer.ColorGrading with { Contrast = contrast };
        var saturation = grading.Saturation;
        if (ImGui.SliderFloat("Saturation", ref saturation, 0f, 2f))
            renderer.ColorGrading = renderer.ColorGrading with { Saturation = saturation };
        var (temperature, tint, blackPoint) = (grading.Temperature, grading.Tint, grading.BlackPoint);
        if (ImGui.SliderFloat("Temperature", ref temperature, -1f, 1f))
            renderer.ColorGrading = renderer.ColorGrading with { Temperature = temperature };
        if (ImGui.SliderFloat("Tint", ref tint, -1f, 1f)) renderer.ColorGrading = renderer.ColorGrading with { Tint = tint };
        if (ImGui.SliderFloat("Black point", ref blackPoint, -0.2f, 0.2f))
            renderer.ColorGrading = renderer.ColorGrading with { BlackPoint = blackPoint };
        Tooltip("Above 0 takes haze out of the shadows, below 0 fades them.");
        foreach (var toneMapper in Enum.GetValues<ToneMapper>())
        {
            if (toneMapper != ToneMapper.Clamp) ImGui.SameLine();
            if (ImGui.RadioButton(toneMapper.ToString(), renderer.ColorGrading.ToneMapper == toneMapper))
                renderer.ColorGrading = renderer.ColorGrading with { ToneMapper = toneMapper };
        }
    }

    private void RenderCameraLook()
    {
        // Part of the compositor's pass, whose time color grading shows.
        if (!Section("Lens and sensor", "look", null)) return;

        var look = renderer.CameraLook;
        var (vignette, fringe, sharpness, grain, softness) = (look.Vignette, look.Fringe, look.Sharpness, look.Grain, look.Softness);
        if (ImGui.SliderFloat("Vignette", ref vignette, 0f, 0.9f)) look = look with { Vignette = vignette };
        if (ImGui.SliderFloat("Color fringes", ref fringe, 0f, 0.005f, "%.4f")) look = look with { Fringe = fringe };
        if (ImGui.SliderFloat("Sharpness", ref sharpness, 0f, 2f)) look = look with { Sharpness = sharpness };
        if (ImGui.SliderFloat("Grain", ref grain, 0f, 0.2f)) look = look with { Grain = grain };
        if (ImGui.SliderFloat("Soft edges", ref softness, 0f, 1f)) look = look with { Softness = softness };
        if (look != renderer.CameraLook) renderer.CameraLook = look;
    }

    private void RenderAllPasses()
    {
        if (_timer is null || !ImGui.CollapsingHeader("All passes###passes")) return;
        if (!ImGui.BeginTable("##passes", 2, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp)) return;

        foreach (var (label, milliseconds) in _milliseconds)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.Text(label);
            ImGui.TableNextColumn();
            ImGui.Text($"{milliseconds:F2} ms");
        }

        if (_frame is var (inPasses, frame))
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextColored(Muted, "Between passes");
            ImGui.TableNextColumn();
            ImGui.TextColored(Muted, $"{frame - inPasses:F2} ms");
        }

        ImGui.EndTable();
    }

    /// <summary>A collapsible section whose header shows its GPU time; returns whether it is open.</summary>
    /// <param name="id">Keeps the section open or closed while its title and time change.</param>
    private static bool Section(string title, string id, double? milliseconds) =>
        ImGui.CollapsingHeader(milliseconds is { } ms ? $"{title}   {ms:F2} ms###{id}" : $"{title}###{id}",
            ImGuiTreeNodeFlags.DefaultOpen);

    private void PassTimes(params ReadOnlySpan<string> passes)
    {
        foreach (var pass in passes)
            if (_milliseconds.TryGetValue(pass, out var milliseconds))
                ImGui.TextColored(Muted, $"  {pass}: {milliseconds:F2} ms");
    }

    /// <summary>The summed smoothed time of the passes measured last, or null when none of them was.</summary>
    private double? Time(params ReadOnlySpan<string> passes)
    {
        double? sum = null;
        foreach (var pass in passes)
            if (_milliseconds.TryGetValue(pass, out var milliseconds))
                sum = (sum ?? 0) + milliseconds;
        return sum;
    }

    private static void Tooltip(string text)
    {
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(text);
    }

    /// <summary>
    /// Hands the renderer a timer while measuring, takes in the times that reached the CPU and asks for the next ones.
    /// The renderer has submitted its passes by the time widgets render, and starts the next frame's only after.
    /// </summary>
    private void UpdateTimer(bool measure)
    {
        measure &= loader.Gpu.Device.HasFeature(FeatureName.TimestampQuery);
        if (!measure)
        {
            StopTimer();
            return;
        }

        if (_timer is null)
        {
            _timer = new GpuTimer(loader.Gpu.Device);
            renderer.GpuTimer = _timer;
        }

        try
        {
            if (_timer.TryTake() is { } times) Accumulate(times);
        }
        catch (InvalidOperationException e)
        {
            logger.LogError(e, "Reading GPU times failed; measuring stops");
            _measure = false;
            StopTimer();
            return;
        }

        _timer.Request(loader.Gpu.Queue);
    }

    private void Accumulate(GpuFrameTimes times)
    {
        // Some passes run only in some frames (cached shadow cascades), so a missing one counts as zero.
        foreach (var label in _milliseconds.Keys.ToArray())
        {
            if (times.Passes.Any(pass => pass.Label == label)) continue;
            var decayed = Smooth(_milliseconds[label], 0);
            if (decayed < Negligible) _milliseconds.Remove(label);
            else _milliseconds[label] = decayed;
        }

        foreach (var (label, milliseconds) in times.Passes)
            _milliseconds[label] = _milliseconds.TryGetValue(label, out var previous)
                ? Smooth(previous, milliseconds)
                : milliseconds;

        _frame = _frame is var (inPasses, frame)
            ? (Smooth(inPasses, times.InPasses), Smooth(frame, times.Frame))
            : (times.InPasses, times.Frame);

        static double Smooth(double previous, double next) => previous + (next - previous) * Smoothing;
    }

    private void StopTimer()
    {
        if (_timer is null) return;
        if (ReferenceEquals(renderer.GpuTimer, _timer)) renderer.GpuTimer = null;
        _timer.Dispose();
        _timer = null;
        _milliseconds.Clear();
        _frame = null;
    }

    public void Dispose() => StopTimer();
}
