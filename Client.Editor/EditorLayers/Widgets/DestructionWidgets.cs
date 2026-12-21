using System.Numerics;
using Client.Game;
using Client.Networking;
using Client.Renderer.PbrRenderer;
using Common.Ecs;
using Common.Physics;
using Common.Rpc;
using Hexa.NET.ImGui;

namespace Client.Editor.EditorLayers.Widgets;

/// <summary>
/// Destruction through the servers (P9, P13.1): build a house where the middle of the view meets the world, bore a beam
/// or slice a plane along the view. The servers cut and every client that sees it cuts its copy the same way.
/// </summary>
internal sealed class DestructionWidgets(
    ClientNetworkManager network,
    ClientPhysicsSystem physics,
    ClientDestruction destruction,
    NClientEcsWorld world,
    ICamera camera) : IEditorWidget
{
    /// <summary>How far aiming and beams reach.</summary>
    private const f32 Reach = 200;

    private bool _windowOpen = true;
    private i32 _width = 6, _depth = 6, _rows = 3;
    private f32 _beamRadius = 0.6f, _tiltDegrees = 20;
    private string _status = "";

    public void RenderMenu()
    {
        if (!ImGui.BeginMenu("Physics"))
            return;
        ImGui.MenuItem("Destruction", string.Empty, ref _windowOpen);
        ImGui.EndMenu();
    }

    public void Render()
    {
        if (!_windowOpen)
            return;

        // End must follow every Begin, also when Begin returns false (collapsed, or a hidden dock tab).
        if (ImGui.Begin("Destruction", ref _windowOpen))
        {
            ImGui.TextWrapped("Aims at the middle of the view. The servers build and cut; every client sees it.");
            var view = camera.Views.Shown;
            var (forward, right, _) = view.Rays;
            forward = Vector3.Normalize(forward);

            ImGui.SeparatorText("House");
            ImGui.SliderInt("Width", ref _width, 2, 16);
            ImGui.SliderInt("Depth", ref _depth, 2, 16);
            ImGui.SliderInt("Rows", ref _rows, 1, 8);
            if (ImGui.Button("Build where I look")) Build(view.Position, forward);

            ImGui.SeparatorText("Cut");
            ImGui.SliderFloat("Beam radius", ref _beamRadius, 0.1f, 3, "%.2f m");
            if (ImGui.Button("Bore along the view"))
                Cut(new CutTool(CutToolKind.Beam, view.Position + forward * (Reach / 2), forward * (Reach / 2), _beamRadius));
            ImGui.SliderFloat("Slice tilt", ref _tiltDegrees, -80, 80, "%.0f°");
            ImGui.SetItemTooltip("0° slices level with the view's horizon; tilted, the top slides off.");
            if (ImGui.Button("Slice through the view"))
            {
                var up = Vector3.Normalize(Vector3.Cross(Vector3.Normalize(right), forward));
                var tilt = _tiltDegrees * MathF.PI / 180;
                var normal = Vector3.Normalize(up * MathF.Cos(tilt) + Vector3.Normalize(right) * MathF.Sin(tilt));
                Cut(new CutTool(CutToolKind.Plane, view.Position, normal, 0));
            }

            ImGui.Separator();
            if (_status.Length > 0) ImGui.TextWrapped(_status);
            var (cut, restored, requested, mismatched) = destruction.Counts;
            ImGui.TextDisabled($"Here: {cut} cuts replayed, {mismatched} came out different, {requested} asked for, {restored} restored");
        }

        ImGui.End();
    }

    private void Build(Vector3 eye, Vector3 forward)
    {
        RayHit? hit;
        using (world.Sync.EnterScope()) hit = physics.Physics.RayCast(eye, forward, Reach);
        if (hit is not { } found)
        {
            _status = "Nothing to build on there.";
            return;
        }

        var facing = -forward with { Y = 0 };
        var yaw = facing.LengthSquared() < 1e-6f ? 0 : MathF.Atan2(facing.X, facing.Z);
        _status = network.BuildStructure(found.Point, yaw, (u8)_width, (u8)_depth, (u8)_rows)
            ? $"Asked to build at {found.Point:F1}."
            : "Not connected to a game server.";
    }

    private void Cut(in CutTool tool)
    {
        var asked = network.CutStructures(tool);
        _status = asked == 0 ? "Not connected to a game server." : $"Asked {asked} server(s) to cut.";
    }
}
