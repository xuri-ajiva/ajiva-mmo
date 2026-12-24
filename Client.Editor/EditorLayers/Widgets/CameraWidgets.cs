using System.Numerics;
using Client.Game;
using Client.Renderer.PbrRenderer;
using Hexa.NET.ImGui;

namespace Client.Editor.EditorLayers.Widgets;

/// <summary>Walking or flying, detaching the camera, and what of the physics to draw.</summary>
internal sealed class CameraWidgets(PlayerCamera camera, WalkingPlayer player, PhysicsDebugView debug) : IEditorWidget
{
    private bool _windowOpen = true;

    public void RenderMenu()
    {
        if (!ImGui.BeginMenu("Camera")) return;
        ImGui.MenuItem("Camera and debug view", string.Empty, ref _windowOpen);
        ImGui.EndMenu();
    }

    public void Render()
    {
        if (!_windowOpen) return;

        // End must follow every Begin, also when Begin returns false (collapsed, or a hidden dock tab).
        if (ImGui.Begin("Camera", ref _windowOpen))
            RenderContent();

        ImGui.End();
    }

    internal void RenderContent()
    {
        ImGui.SeparatorText("Player");
        var walks = camera.Walks;
        if (ImGui.RadioButton($"Fly##player", !walks)) camera.Walks = false;
        ImGui.SameLine();
        if (ImGui.RadioButton($"Walk ({PlayerCamera.WalkKey})##player", walks)) camera.Walks = true;
        ImGui.SetItemTooltip("WASD walks, Shift runs, Space jumps, the right mouse button looks around.");
        if (player.State is { } state)
            ImGui.TextDisabled($"{state.Velocity.Length():F1} m/s, {(state.IsGrounded ? "on the ground" : "in the air")}");

        ImGui.SeparatorText("Flying");
        var speed = camera.FlyingSpeed;
        if (ImGui.SliderFloat("Speed", ref speed, FreeCamera.MinMovementSpeed, FreeCamera.MaxMovementSpeed, "%.4g m/s", ImGuiSliderFlags.Logarithmic))
            camera.FlyingSpeed = speed;
        ImGui.SetItemTooltip("Also the mouse wheel while the right button is held. Shift is faster.");
        var position = camera.ControlledPosition;
        ImGui.TextUnformatted($"{position.X:F4}, {position.Y:F4}, {position.Z:F4}");
        var farthest = MathF.Max(MathF.Abs(position.X), MathF.Max(MathF.Abs(position.Y), MathF.Abs(position.Z)));
        ImGui.TextDisabled($"Positions here are {(MathF.BitIncrement(farthest) - farthest) * 1000:G3} mm apart");
        ImGui.SetItemTooltip("They are 32 bit floats, so the farther from the origin, the coarser. Slower than one step a frame doesn't move.");

        ImGui.SeparatorText("Detached camera");
        var detached = camera.Detached;
        if (ImGui.RadioButton("None", detached == DetachedCamera.None)) camera.Detached = DetachedCamera.None;
        ImGui.SameLine();
        if (ImGui.RadioButton($"Free ({PlayerCamera.FreeKey})", detached == DetachedCamera.Free)) camera.Detached = DetachedCamera.Free;
        ImGui.SetItemTooltip("Takes over: culling, simulation and streaming go by it. The player stays where it is.");
        ImGui.SameLine();
        if (ImGui.RadioButton($"Only look ({PlayerCamera.ObserveKey})", detached == DetachedCamera.Observer))
            camera.Detached = DetachedCamera.Observer;
        ImGui.SetItemTooltip("Everything goes on by the player's camera, so you see from outside what it leaves out.\n" +
                             "What is hidden behind other things is drawn while you look; only the view's edges cull.");

        ImGui.SeparatorText("Show");
        var colliders = debug.Colliders;
        if (ImGui.Checkbox("Colliders", ref colliders)) debug.Colliders = colliders;
        ImGui.SameLine();
        var volumes = debug.Volumes;
        if (ImGui.Checkbox("Volumes", ref volumes)) debug.Volumes = volumes;
        var radius = debug.Radius;
        if (ImGui.SliderFloat("Colliders within", ref radius, 5, 200, "%.0f m")) debug.Radius = radius;
        if (colliders)
            Legend(("level", PhysicsDebugView.Level), ("resting", PhysicsDebugView.Resting), ("moving", PhysicsDebugView.Moving),
                ("kinematic", PhysicsDebugView.Kinematic), ("player", PhysicsDebugView.Player));
        if (volumes)
            Legend(("deletes", PhysicsDebugView.Deletes), ("gravity", PhysicsDebugView.Gravity), ("wind, drag", PhysicsDebugView.Wind),
                ("only a trigger", PhysicsDebugView.Trigger), ("mood", PhysicsDebugView.Mood));
        var (shown, leftOut) = debug.Lines;
        if (leftOut > 0) ImGui.TextWrapped($"{shown:N0} lines; {leftOut:N0} more were too many. Lower the distance.");
    }

    private static void Legend(params ReadOnlySpan<(string Name, Vector4 Color)> entries)
    {
        for (var i = 0; i < entries.Length; i++)
        {
            if (i > 0) ImGui.SameLine();
            ImGui.TextColored(entries[i].Color with { W = 1 }, entries[i].Name);
        }
    }
}
