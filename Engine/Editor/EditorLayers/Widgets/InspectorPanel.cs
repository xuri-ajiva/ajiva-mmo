using Engine.Editor.Workspace;
using Engine.Client.Renderer;
using Hexa.NET.ImGui;

namespace Engine.Editor.EditorLayers.Widgets;

/// <summary>
/// Unified Inspector panel driven by <see cref="EditorSelection"/>. Shows the components of a live entity
/// (<see cref="LiveEntityInspector"/>), editable node/component properties in Shadow Worlds, and asset info when an
/// asset is selected.
/// </summary>
public sealed class InspectorPanel(EditorWorkspace workspace, LiveEntityInspector live) : IEditorWidget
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
                    live.Render(sel.LiveEntity);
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
}
