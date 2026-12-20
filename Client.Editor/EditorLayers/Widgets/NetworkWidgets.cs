using System.Numerics;
using Client.Editor.Management;
using Client.Game;
using Client.Networking;
using Client.Renderer;
using Client.Wgsl;
using Common.Assets;
using Common.Ecs;
using Hexa.NET.ImGui;
using Serilog;

namespace Client.Editor.EditorLayers.Widgets;

public class NetworkWidgets(
    ClientGameLogic gameLogic,
    NClientEcsWorld world,
    PlayerInputSystem inputSystem,
    ManagementClient managementClient,
    ClientNetworkManager clientNetwork,
    Scene scene) : IEditorWidget
{
    private bool _networkInfoEnabled = true, _managementInfoEnabled = true;
    private string _prefabKey = "rotating-box";

    private const string CaptureFile = "network_capture.ajrp";

    private static void RunInBackground(Func<Task> action, string failure) => _ = Task.Run(async () =>
    {
        try
        {
            await action();
        }
        catch (Exception e)
        {
            Log.Error(e, "{Failure}", failure);
        }
    });
    private bool serverRegionGizmosEnabled = false;

    public void Render()
    {
        // End must follow every Begin, also when Begin returns false (collapsed, or a hidden dock tab).
        var showNetworkInfo = _networkInfoEnabled;
        if (showNetworkInfo && ImGui.Begin("Network Entities", ref _networkInfoEnabled))
        {
            ImGui.Text($"RenderVersion: {world.Renderable.Revision}");
            ImGui.SameLine();
            ImGui.Text($"EntityCount: {gameLogic.EntityCount}");

            ImGui.Text($"Player Position: {inputSystem.CurrentPosition}");
            ImGui.SameLine();
            ImGui.Text($"Player Rotation: {inputSystem.CurrentRotation}");

            ImGui.Separator();

            // Entity list
            ImGui.Text("Entities (first 200):");
            if (ImGui.BeginTable("entityTable", 6,
                    ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable))
            {
                ImGui.TableSetupColumn("ECS", ImGuiTableColumnFlags.WidthFixed, 50);
                ImGui.TableSetupColumn("Net", ImGuiTableColumnFlags.WidthFixed, 50);
                ImGui.TableSetupColumn("Mesh", ImGuiTableColumnFlags.WidthFixed, 80);
                ImGui.TableSetupColumn("Position");
                ImGui.TableSetupColumn("Rotation");
                ImGui.TableSetupColumn("Scale");
                ImGui.TableHeadersRow();

                using var sync = gameLogic.World.Sync.EnterScope();
                var listed = 0;
                foreach (var entityId in gameLogic.World.Query(gameLogic.World.Position))
                {
                    if (++listed > 200) break;
                    var networkId = gameLogic.GetNetworkId(entityId);
                    if (!gameLogic.World.TryGetPlacement(entityId, out var transform)) continue;

                    var mesh = gameLogic.World.Renderable.TryGet(entityId, out var renderable)
                        ? renderable.Mesh.IsEmpty ? "<cube>" : renderable.Mesh.ToString()[..8]
                        : "<none>";

                    ImGui.TableNextRow();
                    ImGui.TableSetColumnIndex(0);
                    ImGui.Text($"{entityId.Index}");
                    ImGui.TableSetColumnIndex(1);
                    ImGui.Text($"{networkId}");
                    ImGui.TableSetColumnIndex(2);
                    ImGui.Text(mesh);
                    ImGui.TableSetColumnIndex(3);
                    ImGui.Text($"{transform.Position.ToString()}");
                    ImGui.TableSetColumnIndex(4);
                    ImGui.Text($"{transform.Rotation.ToString()}");
                    ImGui.TableSetColumnIndex(5);
                    ImGui.Text($"{transform.Scale.ToString()}");
                }

                ImGui.EndTable();
            }
        }

        if (showNetworkInfo) ImGui.End();

        // End must follow every Begin, also when Begin returns false (collapsed, or a hidden dock tab).
        var showManagementInfo = _managementInfoEnabled;
        if (showManagementInfo && ImGui.Begin("Network Management", ref _managementInfoEnabled))
        {
            ImGui.Text($"Cluster State: {managementClient.ClusterState}");
            ImGui.Text($"Connected Servers: {managementClient.Servers.Count}:");
            foreach (var server in managementClient.Servers)
            {
                var region = server.Value.Region;
                var serverInfo = server.Value.Server;
                ImGui.Text($"ServerId: {server.Key}");
                ImGui.Text($"  {region.ReadableSpan()}");
                ImGui.Text($"  Ready: {serverInfo.IsReady}");
                ImGui.Text($"  Connected: {serverInfo.ConnectedAt}");
                ImGui.Separator();
            }

            if (clientNetwork.Capture is { } capture)
            {
                ImGui.Text($"Capturing: {capture.CallCount} calls");
                if (ImGui.Button("Stop Capture"))
                    RunInBackground(clientNetwork.StopCaptureAsync, "Failed to save network capture");
            }
            else if (clientNetwork.Replay is { } replay)
            {
                ImGui.Text(replay.Completed
                    ? $"Replay completed: {replay.DispatchCount} calls, {replay.Sent.Count} sent back"
                    : $"Replaying: {replay.Position} / {replay.DispatchCount} calls, next in " +
                      $"{replay.NextCallIn?.TotalMilliseconds ?? 0:0} ms");
                if (replay.SkippedSystems.Count > 0)
                    ImGui.Text($"Skipped systems (other version): {string.Join(", ", replay.SkippedSystems)}");
                if (ImGui.Button("Stop Replay"))
                    RunInBackground(clientNetwork.StopReplayAsync, "Failed to stop network replay");
            }
            else
            {
                ImGui.Text("Not Capturing or Replaying");
                if (ImGui.Button("Capture Network"))
                    clientNetwork.BeginCapture(CaptureFile);

                if (ImGui.Button("Start Replay"))
                    RunInBackground(() => clientNetwork.BeginReplayAsync(CaptureFile), "Failed to start network replay");
            }

            ImGui.SetNextItemWidth(160);
            ImGui.InputText("##prefab", ref _prefabKey, 128);
            ImGui.SetItemTooltip("The key the prefab was cooked with (cook --key); spawns asset <key>/prefab.");
            ImGui.SameLine();
            ImGui.BeginDisabled(string.IsNullOrWhiteSpace(_prefabKey));
            if (ImGui.Button("Spawn Test Entities"))
                managementClient.SpawnTestEntities(AssetId.FromKey($"{_prefabKey.Trim()}/prefab"), revision: 0);
            ImGui.EndDisabled();

            ImGui.SameLine();
            if (ImGui.Button("Trace Cluster Tick"))
                managementClient.TraceClusterTick(clientNetwork.GlobalTicks);
        }

        if (showManagementInfo) ImGui.End();
    }

    private readonly Vector4[] _colors =
    [
        new(1, 0, 0, 1),
        new(0, 1, 0, 1),
        new(0, 0, 1, 1),
        new(1, 1, 0, 1),
        new(1, 0, 1, 1),
        new(0, 1, 1, 1)
    ];

    public void RenderMenu()
    {
        if (ImGui.BeginMenu("Network"))
        {
            ImGui.MenuItem("Network Info", string.Empty, ref _networkInfoEnabled);
            ImGui.MenuItem("Management Info", string.Empty, ref _managementInfoEnabled);
            if (ImGui.MenuItem("Server Region Rendering", string.Empty, ref serverRegionGizmosEnabled))
            {
                if (scene.RenderableInstances.GizmoMeshes.FirstOrDefault() is { } gizmos)
                {
                    foreach (var perServerManagementWorker in managementClient.Servers)
                    {
                        if (serverRegionGizmosEnabled)
                        {
                            var index = (u32)gizmos.InstanceInfos.Length;
                            if (perServerManagementWorker.Value.RegionGizmoEntityId is null)
                            {
                                perServerManagementWorker.Value.RegionGizmoEntityId = index;
                                gizmos._instanceInfos.Add(new TransformInstance());
                            }
                            else
                            {
                                index = perServerManagementWorker.Value.RegionGizmoEntityId.Value;
                            }

                            var instance = new TransformInstance();
                            var area = perServerManagementWorker.Value.Region.Area;
                            // Convert region min/max (in chunk coords) to world-space using grid chunk size
                            var chunkSize = gameLogic.Grid?.GridInfo.ChunkSize.ToVector4().AsVector3() ??
                                            new Vector3(16, 16, 16);
                            var minChunks = area.Min.ToVector4().AsVector3();
                            var maxChunks = area.Max.ToVector4().AsVector3();
                            var minWorld = minChunks * chunkSize;
                            var maxWorld = maxChunks * chunkSize;
                            var sizeWorld = maxWorld - minWorld; // exclusive max -> correct full size in world units
                            var centerWorld = minWorld + maxWorld;
                            sizeWorld.Y = 100;
                            centerWorld.Y = sizeWorld.Y / 2;
                            instance.SetTransform(Matrix4x4.CreateScale(sizeWorld) *
                                                  Matrix4x4.CreateTranslation(centerWorld));
                            instance.HighlightColorRef =
                                _colors[(perServerManagementWorker.Key.Value - 1) % _colors.Length];
                            instance.HighlightColorRef.W *= 0.5f;
                            gizmos.InstanceInfos[(i32)index] = instance;
                        }
                        else
                        {
                            if (perServerManagementWorker.Value.RegionGizmoEntityId is { } entityId)
                            {
                                gizmos.InstanceInfos[(i32)entityId] = new TransformInstance();
                            }
                        }
                    }
                }
            }

            ImGui.EndMenu();
        }
    }
}