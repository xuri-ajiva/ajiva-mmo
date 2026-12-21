using System.Numerics;
using System.Text.Json.Nodes;
using Client.Editor.Assets;
using Client.Editor.Documents;
using Client.Editor.Workspace;
using Common.Assets;
using Hexa.NET.ImGui;
using Server.Common.Assets.Cooking;

namespace Client.Editor.EditorLayers.Widgets;

/// <summary>
/// Edits a material file next to the viewport, which shows every change at once. The materials of the selected node can
/// be opened from here, or become the base of a new one that takes their place.
/// </summary>
internal sealed class MaterialPanel(EditorWorkspace workspace, EditorDocumentManager documents, SourcePublisher publisher,
    ILogger<MaterialPanel> logger) : IEditorWidget
{
    private static readonly Vector4 ProblemColor = new(1f, 0.45f, 0.35f, 1f);
    private static readonly string[] TextureExtensions = [".png", ".jpg", ".jpeg", ".tga"];

    private string _newName = "";
    private i32 _slot;
    private string? _failure;

    public void RenderMenu()
    {
        if (workspace.Materials is not { } materials || !ImGui.BeginMenu("View")) return;
        var open = materials.PanelOpen;
        if (ImGui.MenuItem("Material", string.Empty, ref open)) materials.PanelOpen = open;
        ImGui.EndMenu();
    }

    public void Render()
    {
        if (workspace.Materials is not { PanelOpen: true } materials) return;
        var open = true;
        ImGui.SetNextWindowSize(new Vector2(380, 560), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("Material", ref open))
        {
            RenderSelection(materials);
            if (_failure is not null) Problem(_failure);
            if (materials.Active is { } document) RenderDocument(materials, document);
            else
                ImGui.TextWrapped("Select a node to change its materials, or open a .material.json file from Assets > Project Files.");
        }

        ImGui.End();
        materials.PanelOpen = open;
    }

    private void RenderSelection(MaterialLibrary materials)
    {
        var slots = documents.SelectedMaterials();
        if (slots.Count == 0) return;

        ImGui.SeparatorText("Selected node");
        _slot = Math.Clamp(_slot, 0, slots.Count - 1);
        if (slots.Count > 1)
        {
            var names = slots.Select(slot => slot.Name).ToArray();
            ImGui.Combo("Part", ref _slot, names, names.Length);
        }

        var selected = slots[_slot];
        ImGui.TextWrapped(selected.Reference.Length == 0 ? "No material" : selected.Reference);
        if (selected.File is { } file)
        {
            if (!string.Equals(materials.Active?.FilePath, Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase) &&
                ImGui.Button("Edit it")) Try(() => materials.Active = materials.Open(file));
        }
        else if (materials.Active is { } active && ImGui.Button($"Use {active.Name} here"))
            selected.AssignFile(active.FilePath);

        RenderNew(materials, selected);
    }

    private void RenderNew(MaterialLibrary materials, MaterialSlot slot)
    {
        var folder = Path.Combine(EditorPaths.FindResourcesRoot(), "Materials");
        ImGui.SetNextItemWidth(160);
        ImGui.InputTextWithHint("##new_material", "new-material", ref _newName, 64);
        ImGui.SameLine();
        var name = _newName.Trim();
        var path = Path.Combine(folder, name + MaterialCooker.Suffix);
        ImGui.BeginDisabled(name.Length == 0 || name.AsSpan().ContainsAny(Path.GetInvalidFileNameChars()) || File.Exists(path));
        if (ImGui.Button("New from this"))
            Try(() =>
            {
                materials.Active = materials.Create(path, slot.ReferenceFrom(folder));
                slot.AssignFile(path);
                _newName = "";
            });
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(File.Exists(path) ? "There is a material of that name" : $"Writes {path} and uses it here");
    }

    private void RenderDocument(MaterialLibrary materials, MaterialDocument document)
    {
        ImGui.SeparatorText(document.Name + (document.Dirty ? "*" : ""));

        ImGui.BeginDisabled(!document.Dirty);
        if (ImGui.Button("Save")) Try(document.Save);
        ImGui.SameLine();
        if (ImGui.Button("Revert")) Try(document.Revert);
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(!document.Undo.CanUndo);
        if (ImGui.Button("Undo")) document.Undo.Undo();
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(!document.Undo.CanRedo);
        if (ImGui.Button("Redo")) document.Undo.Redo();
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(!publisher.CanPublish);
        if (ImGui.Button("Cook & Publish"))
            Try(() =>
            {
                document.Save();
                publisher.Publish(new SourceCookInput(document.FilePath));
            });
        ImGui.EndDisabled();

        if (materials.ProblemOf(document) is { } problem) Problem(problem);

        // A frame that only shows the material must not change it, so the fields work on a copy.
        var start = materials.BaseOf(document, out _) ?? MaterialCooker.Plain;
        var source = document.Source.DeepClone().AsObject();
        if (RenderFields(document, source, start) is { } changed)
            document.Change($"{document.Name}: {changed}", source, changed);
    }

    /// <returns>What was changed, or null.</returns>
    private static string? RenderFields(MaterialDocument document, JsonObject source, MaterialData start)
    {
        string? changed = null;
        Check("base", FileField(document, source, "base", "Base", MaterialCooker.Suffix));

        ImGui.SeparatorText("Surface");
        Check("baseColor", JsonFields.ColorAlpha(source, "baseColor", "Color", start.BaseColorFactor));
        Check("metallic", JsonFields.Slider(source, "metallic", "Metallic", start.MetallicFactor, 0, 1, "%.2f"));
        Check("roughness", JsonFields.Slider(source, "roughness", "Roughness", start.RoughnessFactor, 0, 1, "%.2f"));
        Check("normalScale", JsonFields.Slider(source, "normalScale", "Normal strength", start.NormalScale, 0, 2, "%.2f"));
        Check("occlusionStrength", JsonFields.Slider(source, "occlusionStrength", "Occlusion", start.OcclusionStrength, 0, 1, "%.2f"));

        ImGui.SeparatorText("Glow");
        Check("emissive", JsonFields.Color(source, "emissive", "Color", start.EmissiveFactor));
        Check("emissiveStrength", JsonFields.Drag(source, "emissiveStrength", "Strength", start.EmissiveStrength, 0.05f, 0, 1000));

        ImGui.SeparatorText("Transparency");
        Check("alphaMode", JsonFields.Choice(source, "alphaMode", "Mode", start.AlphaMode));
        Check("alphaCutoff", JsonFields.Slider(source, "alphaCutoff", "Mask cutoff", start.AlphaCutoff, 0, 1, "%.2f"));
        Check("doubleSided", JsonFields.Checkbox(source, "doubleSided", "Double sided", start.DoubleSided));

        ImGui.SeparatorText("Textures");
        Texture("baseColorTexture", "Color", start.BaseColorTexture);
        Texture("normalTexture", "Normal", start.NormalTexture);
        Texture("metallicRoughnessTexture", "Metallic (B), roughness (G)", start.MetallicRoughnessTexture);
        Texture("occlusionTexture", "Occlusion (R)", start.OcclusionTexture);
        Texture("emissiveTexture", "Glow", start.EmissiveTexture);
        ImGui.TextDisabled("A texture shows once it is published.");
        return changed;

        void Check(string key, bool edited)
        {
            if (edited) changed = key;
        }

        void Texture(string key, string label, TextureRef inherited)
        {
            Check(key, FileField(document, source, key, label, TextureExtensions));
            if (source.ContainsKey(key) || inherited.IsEmpty) return;
            ImGui.SameLine();
            if (!ImGui.SmallButton($"Take out##{key}")) return;
            source[key] = "";
            changed = key;
        }
    }

    /// <summary>A file relative to the material, typed or dropped from the project's files.</summary>
    private static bool FileField(MaterialDocument document, JsonObject source, string key, string label, params ReadOnlySpan<string> suffixes)
    {
        var text = source[key] is JsonValue value && value.TryGetValue<string>(out var written) ? written : "";
        ImGui.SetNextItemWidth(180);
        var changed = ImGui.InputTextWithHint($"{label}##{key}", source.ContainsKey(key) ? "none" : "from the base", ref text, 256);
        if (EditorDragDrop.TryAccept(key == "base" ? AssetType.Material : AssetType.Texture, out var dropped))
        {
            var known = false;
            foreach (var suffix in suffixes) known |= dropped.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
            if (known)
            {
                var file = Path.GetFullPath(Path.Combine(EditorPaths.FindResourcesRoot(), dropped));
                (text, changed) = (Path.GetRelativePath(document.Directory, file).Replace('\\', '/'), true);
            }
        }

        if (source.ContainsKey(key))
        {
            ImGui.SameLine();
            if (ImGui.SmallButton($"x##{key}"))
            {
                source.Remove(key);
                return true;
            }
        }

        if (changed) source[key] = text;
        return changed;
    }

    private static void Problem(string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, ProblemColor);
        ImGui.TextWrapped(text);
        ImGui.PopStyleColor();
    }

    private void Try(Action action)
    {
        try
        {
            action();
            _failure = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            logger.LogError(e, "The material panel failed");
            _failure = e.Message;
        }
    }
}
