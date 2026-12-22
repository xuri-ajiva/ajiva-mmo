using System.Numerics;
using Client.Renderer.Particles;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Renderers;
using Common.Ecs;
using Hexa.NET.ImGui;

namespace Client.Editor.EditorLayers.Widgets;

/// <summary>ImGui control window for the GPU particle system, presets, and P8c debris fields.</summary>
public sealed class ParticleWidgets(
    Instanced3dDeferredRenderer renderer,
    ICamera camera) : IEditorWidget
{
    private static readonly ParticleEffectKind[] AllEffects = Enum.GetValues<ParticleEffectKind>();
    private static readonly string[] DebrisKindLabels = ["Rock", "Brick", "Glass"];
    private static readonly string[] DebrisMotionLabels = ["Still", "Settling", "Whirl"];

    private bool _windowOpen;
    private f32 _spawnDistance = 5f;
    private f32 _scale = 1f;
    private i32 _debrisKind;
    private i32 _debrisMotion = 1; // Settling

    public void Render()
    {
        var particles = renderer.Particles;
        particles.ReadStats = _windowOpen;
        if (!_windowOpen) return;

        if (ImGui.Begin("Particles", ref _windowOpen))
        {
            RenderSettingsContent(active: true);
            ImGui.Separator();
            RenderSpawnersContent();
        }

        ImGui.End();
    }

    internal void SetStatsActive(bool active) => renderer.Particles.ReadStats = active;

    internal void RenderSettingsContent(bool active)
    {
        var particles = renderer.Particles;
        particles.ReadStats = active;
        var enabled = particles.Enabled;
        if (ImGui.Checkbox("Enabled", ref enabled)) particles.Enabled = enabled;
        ImGui.SameLine();
        var paused = particles.Paused;
        if (ImGui.Checkbox("Paused", ref paused)) particles.Paused = paused;
        ImGui.SameLine();
        var collision = particles.Collision;
        if (ImGui.Checkbox("Depth collision", ref collision)) particles.Collision = collision;
        ImGui.SameLine();
        var flashes = particles.FlashLights;
        if (ImGui.Checkbox("Flash lights", ref flashes)) particles.FlashLights = flashes;
        ImGui.SameLine();
        var gpuLights = particles.ParticleLights;
        if (ImGui.Checkbox("GPU lights", ref gpuLights)) particles.ParticleLights = gpuLights;

        var timeScale = particles.TimeScale;
        if (ImGui.SliderFloat("Time scale", ref timeScale, 0f, 3f, "%.2f")) particles.TimeScale = timeScale;

        var wind = particles.Wind;
        if (ImGui.DragFloat3("Wind", ref wind, 0.1f, -20f, 20f)) particles.Wind = wind;

        var gravity = particles.Gravity;
        if (ImGui.DragFloat3("Gravity", ref gravity, 0.1f, -30f, 30f)) particles.Gravity = gravity;

        if (particles.LatestStats is { } stats)
            ImGui.Text($"Pool: {stats.Alive:N0} alive / {stats.Capacity:N0} capacity ({stats.Dead:N0} free) | Lights: {stats.ActiveLights} | Emitters: {particles.EmitterCount}");
        else
            ImGui.Text($"Emitters: {particles.EmitterCount}");

        if (ImGui.Button("Clear all")) particles.Clear();
    }

    internal void RenderSpawnersContent()
    {
        var particles = renderer.Particles;
        ImGui.SliderFloat("Spawn distance", ref _spawnDistance, 1.5f, 20f, "%.1f m");
        ImGui.SliderFloat("Effect scale", ref _scale, 0.25f, 3f, "%.2f");

        var view = camera.Views.Shown;
        var (forward, _, _) = view.Rays;
        var spawnPos = view.Position + forward * _spawnDistance;

        if (ImGui.CollapsingHeader("Spawn Burst (in front of camera)", ImGuiTreeNodeFlags.DefaultOpen))
            {
                for (var i = 0; i < AllEffects.Length; i++)
                {
                    if (i % 3 != 0) ImGui.SameLine();
                    var kind = AllEffects[i];
                    if (ImGui.Button(kind.ToString()))
                    {
                        var pos = kind == ParticleEffectKind.LaserBeam ? view.Position + forward * 0.8f : spawnPos;
                        var dir = kind == ParticleEffectKind.LaserBeam ? forward : Vector3.UnitY;
                        particles.Burst(kind, pos, dir, _scale);
                    }
                }
            }

            if (ImGui.CollapsingHeader("Add Continuous Emitter"))
            {
                for (var i = 0; i < AllEffects.Length; i++)
                {
                    if (i % 3 != 0) ImGui.SameLine();
                    var kind = AllEffects[i];
                    if (ImGui.Button($"+ {kind}"))
                    {
                        var pos = kind == ParticleEffectKind.LaserBeam ? view.Position + forward * 0.8f : spawnPos;
                        var dir = kind == ParticleEffectKind.LaserBeam ? forward : Vector3.UnitY;
                        particles.Add(ParticleEffects.CreateEmitter(kind, pos, dir, _scale));
                    }
                }
            }

            if (ImGui.CollapsingHeader("P8c Debris Field"))
            {
                ImGui.Combo("Kind", ref _debrisKind, DebrisKindLabels, DebrisKindLabels.Length);
                ImGui.Combo("Motion", ref _debrisMotion, DebrisMotionLabels, DebrisMotionLabels.Length);
                if (ImGui.Button("Spawn Debris Field"))
                {
                    particles.AddDebrisField(spawnPos, new Vector3(2.2f * _scale, 1.0f * _scale, 2.2f * _scale),
                        (DebrisKind)_debrisKind, density: _scale, (DebrisMotion)_debrisMotion);
                }

                ImGui.SameLine();
                if (ImGui.Button("Stir Ahead"))
                {
                    particles.Stir(spawnPos, Vector3.UnitY * (4f * _scale) + forward * (3f * _scale),
                        radius: 5f * _scale, radialPush: 5f * _scale);
                }
            }

            if (particles.EmitterCount > 0 && ImGui.CollapsingHeader("Active Emitters"))
            {
                ParticleEmitterHandle? toRemove = null;
                foreach (var (id, emitter) in particles.Emitters)
                {
                    ImGui.PushID((i32)id);
                    var emEnabled = emitter.Enabled;
                    if (ImGui.Checkbox($"##en", ref emEnabled)) emitter.Enabled = emEnabled;
                    ImGui.SameLine();
                    ImGui.Text($"{emitter.Name} ({emitter.Rate:F0}/s)");
                    ImGui.SameLine();
                    if (ImGui.SmallButton("X")) toRemove = new ParticleEmitterHandle(id);
                    ImGui.PopID();
                }

                if (toRemove is { } handle) particles.Remove(handle);
            }
    }

    public void RenderMenu()
    {
        if (ImGui.BeginMenu("Rendering"))
        {
            ImGui.MenuItem("Particles", string.Empty, ref _windowOpen);
            ImGui.EndMenu();
        }
    }
}
