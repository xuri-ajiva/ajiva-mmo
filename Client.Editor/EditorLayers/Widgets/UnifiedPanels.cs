using System.Numerics;
using Client.Editor.Assets;
using Client.Editor.Management;
using Client.Editor.Workspace;
using Client.Game;
using Client.Networking;
using Client.Renderer;
using Client.Renderer.Instancing;
using Client.Renderer.Renderers;
using Client.Wgsl;
using Common.Assets;
using Common.Ecs;
using Common.Systems;
using Hexa.NET.ImGui;
using Serilog;

namespace Client.Editor.EditorLayers.Widgets;

/// <summary>
/// Unified Asset Browser panel consolidating Browse, Publish &amp; Watch, and Asset Client diagnostics into one window.
/// </summary>
internal sealed class AssetHubPanel(
    SourceBrowserView sourceBrowser,
    AssetBrowserWidgets browser,
    PublishWidgets publish,
    AssetWidgets assetClient) : IEditorWidget, IEditorWidgetStatusRight
{
    private bool _windowOpen = true;

    public void RenderMenu()
    {
        if (ImGui.BeginMenu("View"))
        {
            ImGui.MenuItem("Asset Browser", string.Empty, ref _windowOpen);
            ImGui.EndMenu();
        }
    }

    public void RenderStatusRight() => assetClient.RenderStatusRight();

    public void Render()
    {
        EditorDragDrop.UpdateFrame();
        var pendingFilter = EditorDragDrop.PendingCatalogFilter;
        if (pendingFilter is { } filterType)
        {
            _windowOpen = true;
            browser.SetTypeFilter(filterType);
            EditorDragDrop.PendingCatalogFilter = null;
        }

        if (!_windowOpen)
        {
            browser.ClearPreview();
            return;
        }

        if (ImGui.Begin("Asset Browser", ref _windowOpen, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (ImGui.BeginTabBar("##AssetHubTabs"))
            {
                if (ImGui.BeginTabItem("Project Files"))
                {
                    if (ImGui.BeginChild("##ab_proj", Vector2.Zero)) sourceBrowser.RenderContent();
                    ImGui.EndChild();
                    ImGui.EndTabItem();
                }

                var catFlags = pendingFilter.HasValue ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
                if (ImGui.BeginTabItem("Catalog", catFlags))
                {
                    if (ImGui.BeginChild("##ab_cat", Vector2.Zero)) browser.RenderContent();
                    ImGui.EndChild();
                    ImGui.EndTabItem();
                }

                if (ImGui.BeginTabItem("Publish & Watch"))
                {
                    if (ImGui.BeginChild("##ab_pub", Vector2.Zero)) publish.RenderContent();
                    ImGui.EndChild();
                    ImGui.EndTabItem();
                }

                if (ImGui.BeginTabItem("Asset Client"))
                {
                    if (ImGui.BeginChild("##ab_cli", Vector2.Zero)) assetClient.RenderContent();
                    ImGui.EndChild();
                    ImGui.EndTabItem();
                }

                ImGui.EndTabBar();
            }
        }

        ImGui.End();
    }
}

/// <summary>
/// Unified Rendering panel consolidating Render Settings, Shaders, and global Particle controls.
/// </summary>
internal sealed class RenderingPanel(
    RenderSettingsWidgets renderSettings,
    ParticleWidgets particles,
    IRenderableInstanceCollectionBuilder renderBuilder,
    ShaderWidgets? shaders = null) : IEditorWidget
{
    private bool _windowOpen = false;

    public void RenderMenu()
    {
        if (ImGui.BeginMenu("View"))
        {
            ImGui.MenuItem("Rendering", string.Empty, ref _windowOpen);
            ImGui.EndMenu();
        }
    }

    public void Render()
    {
        if (!_windowOpen)
        {
            renderSettings.SetActive(false);
            particles.SetStatsActive(false);
            return;
        }

        var settingsTab = false;
        var particleTab = false;
        if (ImGui.Begin("Rendering", ref _windowOpen, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (ImGui.BeginTabBar("##RenderingTabs"))
            {
                if (ImGui.BeginTabItem("Settings"))
                {
                    settingsTab = true;
                    if (ImGui.BeginChild("##ren_set", Vector2.Zero))
                    {
                        renderSettings.RenderContent(active: true);
                        ImGui.SeparatorText("Instance Smoothing");
                        ImGui.InputFloat("SmoothingFrames", ref renderBuilder.SmoothingFrames, 0.1f, 1f);
                        ImGui.Checkbox("Chunk colors", ref renderBuilder.ChunkColors);
                        if (ImGui.Button("ReInitialize Renderable Meshes"))
                            renderBuilder.RequestReBuild();
                    }

                    ImGui.EndChild();
                    ImGui.EndTabItem();
                }

                if (shaders is not null && ImGui.BeginTabItem("Shaders"))
                {
                    if (ImGui.BeginChild("##ren_shd", Vector2.Zero)) shaders.RenderContent();
                    ImGui.EndChild();
                    ImGui.EndTabItem();
                }

                if (ImGui.BeginTabItem("Particles"))
                {
                    particleTab = true;
                    if (ImGui.BeginChild("##ren_prt", Vector2.Zero)) particles.RenderSettingsContent(active: true);
                    ImGui.EndChild();
                    ImGui.EndTabItem();
                }

                ImGui.EndTabBar();
            }
        }

        ImGui.End();
        if (!settingsTab) renderSettings.SetActive(false);
        if (!particleTab) particles.SetStatsActive(false);
    }
}

/// <summary>
/// Unified Live Tools panel consolidating Camera &amp; Debug, Cluster &amp; Network (including live Cluster Level Switcher),
/// and Sandbox toys (Destruction, Prefab Spawner, Particle Bursts).
/// </summary>
internal sealed class LiveToolsPanel(
    EditorWorkspace workspace,
    CameraWidgets cameraWidgets,
    DestructionWidgets destructionWidgets,
    ParticleWidgets particleWidgets,
    ManagementClient managementClient,
    ClientNetworkManager clientNetwork,
    ClientGameLogic gameLogic,
    Instanced3dDeferredRenderer renderer,
    PeriodicUpdater periodicUpdater,
    Scene scene) : IEditorWidget, IEditorWidgetStatusCenter
{
    private const string CaptureFile = "network_capture.ajrp";

    private static readonly Vector4[] RegionColors =
    [
        new(1, 0, 0, 0.5f), new(0, 1, 0, 0.5f), new(0, 0, 1, 0.5f),
        new(1, 1, 0, 0.5f), new(1, 0, 1, 0.5f), new(0, 1, 1, 0.5f),
    ];

    private bool _windowOpen = true;
    private bool _serverRegionGizmos;
    private string _prefabKey = "rotating-box";
    private string _switchLevel = "physics-test";
    private bool _clearEntitiesOnSwitch = true;

    public void RenderMenu()
    {
        if (ImGui.BeginMenu("Edit"))
        {
            if (ImGui.MenuItem($"Undo {workspace.Undo.UndoLabel ?? ""}".Trim(), "Ctrl+Z", false, workspace.Undo.CanUndo))
                workspace.Undo.Undo();
            if (ImGui.MenuItem($"Redo {workspace.Undo.RedoLabel ?? ""}".Trim(), "Ctrl+Y", false, workspace.Undo.CanRedo))
                workspace.Undo.Redo();
            ImGui.EndMenu();
        }

        if (ImGui.BeginMenu("View"))
        {
            ImGui.MenuItem("Live Tools", string.Empty, ref _windowOpen);
            ImGui.EndMenu();
        }
    }

    public void RenderStatusCenter()
    {
        var active = workspace.ActiveWorld;
        ImGui.TextColored(new Vector4(.9f, .9f, .5f, 1f), $"{active.Name}: {active.World.EntityCount} entities");
        ImGui.SameLine();
        ImGui.TextColored(new Vector4(.5f, .7f, .95f, 1f),
            $"Static: {active.Scene.RenderableInstances.Meshes.Count} meshes");
    }

    public void Render()
    {
        if (!_windowOpen) return;

        if (ImGui.Begin("Live Tools", ref _windowOpen, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (ImGui.BeginTabBar("##LiveToolsTabs"))
            {
                if (ImGui.BeginTabItem("Camera & Debug"))
                {
                    if (ImGui.BeginChild("##lt_cam", Vector2.Zero))
                    {
                        cameraWidgets.RenderContent();
                        ImGui.SeparatorText("Overlays");
                        if (ImGui.Checkbox("Server Region Gizmos", ref _serverRegionGizmos))
                            UpdateRegionGizmos();

                        if (renderer.PixelReadResult is { } pick)
                            ImGui.TextDisabled($"Pick: obj={pick.ObjectId} inst={pick.InstanceId} depth={pick.Depth:F4}");
                    }

                    ImGui.EndChild();
                    ImGui.EndTabItem();
                }

                if (ImGui.BeginTabItem("Cluster & Network"))
                {
                    if (ImGui.BeginChild("##lt_net", Vector2.Zero)) RenderClusterTab();
                    ImGui.EndChild();
                    ImGui.EndTabItem();
                }

                if (ImGui.BeginTabItem("Sandbox"))
                {
                    if (ImGui.BeginChild("##lt_sbx", Vector2.Zero)) RenderSandboxTab();
                    ImGui.EndChild();
                    ImGui.EndTabItem();
                }

                ImGui.EndTabBar();
            }
        }

        ImGui.End();
    }

    private void RenderClusterTab()
    {
        ImGui.Text($"Cluster: {managementClient.ClusterState}  |  Workers: {managementClient.Servers.Count}");

        ImGui.SeparatorText("Switch Cluster Level");
        ImGui.SetNextItemWidth(170);
        ImGui.InputText("##switch_level", ref _switchLevel, 128);
        ImGui.SameLine();
        ImGui.Checkbox("Clear entities", ref _clearEntitiesOnSwitch);
        ImGui.SameLine();
        ImGui.BeginDisabled(string.IsNullOrWhiteSpace(_switchLevel));
        if (ImGui.Button("Switch"))
            managementClient.SwitchLevel(_switchLevel, _clearEntitiesOnSwitch);
        ImGui.EndDisabled();

        ImGui.SeparatorText("Diagnostics");
        if (ImGui.Button("Trace Cluster Tick"))
            managementClient.TraceClusterTick(clientNetwork.GlobalTicks);
        ImGui.SameLine();
        if (ImGui.Button("Trace Render"))
            periodicUpdater.TraceNext(UpdateCycle.Render);
        ImGui.SameLine();
        if (ImGui.Button("Trace Update"))
            periodicUpdater.TraceNext(UpdateCycle.Update);

        ImGui.SeparatorText("Capture / Replay");
        if (clientNetwork.Capture is { } capture)
        {
            ImGui.Text($"Capturing: {capture.CallCount} calls");
            if (ImGui.Button("Stop Capture"))
                RunInBackground(clientNetwork.StopCaptureAsync, "Failed to save network capture");
        }
        else if (clientNetwork.Replay is { } replay)
        {
            ImGui.Text(replay.Completed
                ? $"Replay completed: {replay.DispatchCount} calls"
                : $"Replaying: {replay.Position} / {replay.DispatchCount}");
            if (ImGui.Button("Stop Replay"))
                RunInBackground(clientNetwork.StopReplayAsync, "Failed to stop network replay");
        }
        else
        {
            if (ImGui.Button("Capture Network")) clientNetwork.BeginCapture(CaptureFile);
            ImGui.SameLine();
            if (ImGui.Button("Start Replay"))
                RunInBackground(() => clientNetwork.BeginReplayAsync(CaptureFile), "Failed to start network replay");
        }

        if (managementClient.Servers.Count > 0 && ImGui.CollapsingHeader("Workers"))
        {
            foreach (var server in managementClient.Servers)
            {
                ImGui.BulletText($"Server {server.Key}: {server.Value.Region.ReadableSpan()} (Ready: {server.Value.Server.IsReady})");
            }
        }
    }

    private void RenderSandboxTab()
    {
        ImGui.SeparatorText("Spawn Prefab Grid");
        ImGui.SetNextItemWidth(160);
        ImGui.InputText("##prefab_spawn", ref _prefabKey, 128);
        ImGui.SameLine();
        ImGui.BeginDisabled(string.IsNullOrWhiteSpace(_prefabKey));
        if (ImGui.Button("Spawn Test Entities"))
            managementClient.SpawnTestEntities(AssetId.FromKey($"{_prefabKey.Trim()}/prefab"), revision: 0);
        ImGui.EndDisabled();

        if (ImGui.CollapsingHeader("Destruction", ImGuiTreeNodeFlags.DefaultOpen))
            destructionWidgets.RenderContent();

        if (ImGui.CollapsingHeader("Particle Bursts & Debris"))
            particleWidgets.RenderSpawnersContent();
    }

    private void UpdateRegionGizmos()
    {
        if (scene.RenderableInstances.GizmoMeshes.FirstOrDefault() is not { } gizmos) return;
        foreach (var worker in managementClient.Servers)
        {
            if (_serverRegionGizmos)
            {
                u32 index;
                if (worker.Value.RegionGizmoEntityId is null)
                {
                    index = (u32)gizmos.InstanceInfos.Length;
                    worker.Value.RegionGizmoEntityId = index;
                    gizmos._instanceInfos.Add(new TransformInstance());
                }
                else
                {
                    index = worker.Value.RegionGizmoEntityId.Value;
                }

                var area = worker.Value.Region.Area;
                var chunkSize = gameLogic.Grid?.GridInfo.ChunkSize.ToVector4().AsVector3() ?? new Vector3(16, 16, 16);
                var minWorld = area.Min.ToVector4().AsVector3() * chunkSize;
                var maxWorld = area.Max.ToVector4().AsVector3() * chunkSize;
                var sizeWorld = maxWorld - minWorld;
                var centerWorld = (minWorld + maxWorld) * 0.5f;
                sizeWorld.Y = 100;
                centerWorld.Y = 50;

                // DefaultGizmoCubeMesh spans [-1, +1] (2x2x2), so scale by half-extents.
                var instance = new TransformInstance();
                instance.SetTransform(Matrix4x4.CreateScale(sizeWorld * 0.5f) * Matrix4x4.CreateTranslation(centerWorld));
                instance.HighlightColorRef = RegionColors[(worker.Key.Value - 1) % RegionColors.Length];
                gizmos.InstanceInfos[(i32)index] = instance;
            }
            else if (worker.Value.RegionGizmoEntityId is { } entityId)
            {
                gizmos.InstanceInfos[(i32)entityId] = new TransformInstance();
            }
        }
    }

    private static void RunInBackground(Func<Task> action, string failure) => _ = Task.Run(async () =>
    {
        try { await action(); }
        catch (Exception e) { Log.Error(e, "{Failure}", failure); }
    });
}
