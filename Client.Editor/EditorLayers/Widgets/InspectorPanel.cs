using System.Numerics;
using Client.Editor.Workspace;
using Client.Renderer;
using Common.Ecs;
using Hexa.NET.ImGui;

namespace Client.Editor.EditorLayers.Widgets;

/// <summary>
/// Unified Inspector panel driven by <see cref="EditorSelection"/>. Shows read-only live ECS components in the Live
/// World (never silently mutating server state), editable node/component properties in Shadow Worlds, and asset info
/// when an asset is selected.
/// </summary>
public sealed class InspectorPanel(EditorWorkspace workspace) : IEditorWidget
{
    private bool _windowOpen = true;

    /// <summary>Optional hook for E3/E4 document editors to draw editable node/component fields.</summary>
    public Action<RenderWorld, string>? RenderDocumentInspector { get; set; }

    public ref bool WindowOpen => ref _windowOpen;

    public void RenderMenu()
    {
        if (ImGui.BeginMenu("View"))
        {
            ImGui.MenuItem("Inspector", string.Empty, ref _windowOpen);
            ImGui.EndMenu();
        }
    }

    public void Render()
    {
        if (!_windowOpen) return;

        if (ImGui.Begin("Inspector", ref _windowOpen))
        {
            var sel = workspace.Selection;
            switch (sel.Kind)
            {
                case SelectionKind.None:
                    ImGui.TextDisabled("Nothing selected. Click an entity in the Scene Tree or viewport.");
                    break;
                case SelectionKind.LiveEntity:
                    RenderLiveEntity(sel.LiveEntity);
                    break;
                case SelectionKind.DocumentNode:
                    if (sel.DocumentWorld is not null && sel.DocumentNodeId is not null && RenderDocumentInspector is not null)
                        RenderDocumentInspector(sel.DocumentWorld, sel.DocumentNodeId);
                    else
                        ImGui.TextDisabled($"Document node: {sel.DocumentNodeId}");
                    break;
                case SelectionKind.Asset:
                    ImGui.SeparatorText("Selected Asset");
                    if (sel.AssetKey is not null) ImGui.Text($"Key: {sel.AssetKey}");
                    ImGui.Text($"AssetId: {sel.AssetId}");
                    break;
            }
        }

        ImGui.End();
    }

    private void RenderLiveEntity(EntityId entity)
    {
        var ecs = workspace.LiveWorld.World;
        using var sync = ecs.Sync.EnterScope();

        if (!ecs.IsAlive(entity))
        {
            ImGui.TextDisabled($"Entity #{entity.Index} is no longer alive.");
            return;
        }

        ImGui.Text($"Live Entity #{entity.Index} (gen {entity.Generation})");
        if (ecs.IsOwnEntity(entity))
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(0.35f, 0.9f, 0.95f, 1f), "[Local Player]");
        }

        ImGui.TextDisabled("Read-only: server is authoritative.");
        ImGui.Separator();

        if (ecs.TryGetPlacement(entity, out var placement))
        {
            ImGui.SeparatorText("Transform");
            ImGui.Text($"Position: {placement.Position.X:F2}, {placement.Position.Y:F2}, {placement.Position.Z:F2} (level {placement.Level})");
            ImGui.Text($"Rotation: {placement.Rotation.X:F3}, {placement.Rotation.Y:F3}, {placement.Rotation.Z:F3}, {placement.Rotation.W:F3}");
            ImGui.Text($"Scale:    {placement.Scale.X:F2}, {placement.Scale.Y:F2}, {placement.Scale.Z:F2}");
        }

        if (ecs.NetState.TryGet(entity, out var net))
        {
            ImGui.SeparatorText("Network");
            ImGui.Text($"NetEntId:    {net.Id}");
            ImGui.Text($"CreatedTick: {net.CreatedTick}");
            if (net.DeletedTick is { } del) ImGui.Text($"DeletedTick: {del}");
            if (ecs.Grid is not null && ecs.Position.TryGet(entity, out var p))
            {
                var chunk = ecs.Grid.GetChunkCoord(p.Value, p.Level);
                ImGui.Text($"Chunk:       ({chunk.X}, {chunk.Y}, {chunk.Z})");
            }
        }

        if (ecs.Store<Velocity>().TryGet(entity, out var vel))
        {
            ImGui.SeparatorText("Velocity");
            ImGui.Text($"Linear:  {vel.Linear.X:F2}, {vel.Linear.Y:F2}, {vel.Linear.Z:F2} ({vel.Linear.Length():F2} m/s)");
            ImGui.Text($"Angular: {vel.Angular.X:F2}, {vel.Angular.Y:F2}, {vel.Angular.Z:F2}");
            ImGui.Text($"Resting: {vel.Resting}");
        }

        if (ecs.Store<RigidBody>().TryGet(entity, out var rb))
        {
            ImGui.SeparatorText("RigidBody");
            ImGui.Text($"Type:     {rb.Type}");
            ImGui.Text($"Shape:    {rb.Shape} ({rb.Size.X:F2}, {rb.Size.Y:F2}, {rb.Size.Z:F2})");
            ImGui.Text($"Material: {rb.Material}");
        }

        if (ecs.Renderable.TryGet(entity, out var renderable))
        {
            ImGui.SeparatorText("Renderable");
            ImGui.Text($"Mesh:     {renderable.Mesh}");
            ImGui.Text($"Material: {renderable.Material}");
        }

        if (ecs.PointLight.TryGet(entity, out var light))
        {
            ImGui.SeparatorText("PointLight");
            ImGui.Text($"Color: {light.Color.X:F2}, {light.Color.Y:F2}, {light.Color.Z:F2}  Intensity: {light.Intensity:F2}  Radius: {light.Radius:F2}");
        }

        if (ecs.Animator.TryGet(entity, out var anim))
        {
            ImGui.SeparatorText("Animator");
            ImGui.Text($"Clip: {anim.Clip}  Time: {anim.Time:F2}s  Speed: {anim.Speed:F2}  Loop: {anim.Loop}");
        }
    }
}
