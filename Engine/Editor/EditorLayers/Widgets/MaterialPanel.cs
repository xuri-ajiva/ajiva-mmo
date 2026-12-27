using System.Numerics;
using System.Text.Json.Nodes;
using Engine.Editor.Assets;
using Engine.Editor.Documents;
using Engine.Editor.Workspace;
using Engine.Common.Core.Assets;
using Hexa.NET.ImGui;
using Engine.Server.Core.Assets.Cooking;

namespace Engine.Editor.EditorLayers.Widgets;

/// <summary>
/// Edits a material file next to the viewport, which shows every change at once. It shows the material of the selected
/// node unless a file was opened. A material of a model has no file; the first change to it makes one that takes its place.
/// </summary>
internal sealed class MaterialPanel(EditorWorkspace workspace, EditorDocumentManager documents, SourcePublisher publisher,
    AssetBrowserWidgets catalog, ILogger<MaterialPanel> logger) : IEditorWidget
{
    private static readonly Vector4 ProblemColor = new(1f, 0.45f, 0.35f, 1f);
    private static readonly string[] TextureExtensions = [".png", ".jpg", ".jpeg", ".tga"];

    private static string NewFolder => Path.Combine(EditorPaths.FindContentRoot(), "Materials");

    private readonly ProjectFilePicker _pictures = new(TextureExtensions), _materials = new(MaterialCooker.Suffix);

    /// <summary>The material shown because its node is selected; one that was opened stays when the selection changes.</summary>
    private MaterialDocument? _followed;

    /// <summary>The last file worked on, to use it for other nodes too.</summary>
    private MaterialDocument? _recent;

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
            var slot = RenderSelection(materials);
            if (_failure is not null) Problem(_failure);
            if (materials.Active is { } document) RenderDocument(materials, document);
            else if (slot is not null) RenderSlot(materials, slot);
            else
                ImGui.TextWrapped("Select a node to change its materials, or open a .material.json file from Assets > Project Files.");
        }

        ImGui.End();
        materials.PanelOpen = open;
    }

    /// <returns>The part of the selection whose material is shown, or null.</returns>
    private MaterialSlot? RenderSelection(MaterialLibrary materials)
    {
        if (documents.SelectedPrefabFile() is { } prefab)
        {
            ImGui.TextWrapped($"What the selected node looks like is up to {Path.GetFileName(prefab)}.");
            if (ImGui.Button("Open the prefab")) documents.OpenPrefab(prefab);
        }

        var slots = documents.SelectedMaterials();
        if (slots.Count == 0) return null;

        ImGui.SeparatorText("Selected node");
        _slot = Math.Clamp(_slot, 0, slots.Count - 1);
        if (slots.Count > 1)
        {
            var names = slots.Select(slot => slot.Name).ToArray();
            ImGui.Combo("Part", ref _slot, names, names.Length);
        }

        var selected = slots[_slot];
        ImGui.TextWrapped(selected.Reference.Length == 0 ? "No material" : selected.Reference);
        var file = selected.File is { } named ? Path.GetFullPath(named) : null;
        if (materials.Active is null || materials.Active == _followed)
            Try(() => materials.Active = _followed = file is null ? null : materials.Open(file));
        else if (!SameFile(materials.Active.FilePath, file) && ImGui.Button("Show it"))
            materials.Active = null;

        if (materials.Active is not null) _recent = materials.Active;
        if (_recent is not null && !SameFile(_recent.FilePath, file))
        {
            var published = !selected.IsLive || catalog.ContainsAsset(_recent.Id);
            ImGui.BeginDisabled(!published);
            if (ImGui.Button($"Use {_recent.Name} here")) selected.AssignFile(_recent.FilePath);
            ImGui.EndDisabled();
            if (!published && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("Its server can only use it once it is published");
        }

        if (selected.IsLive && file is not null)
            ImGui.TextDisabled("Changes show only in this editor until they are published.");
        if (selected.Reference.Length > 0 && !selected.IsLive) RenderNew(materials, selected);
        return selected;

        static bool SameFile(string path, string? other) => string.Equals(path, other, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A material without a file: it can be looked at, and becomes a file with the first change.</summary>
    private void RenderSlot(MaterialLibrary materials, MaterialSlot slot)
    {
        MaterialData? start = MaterialCooker.Plain;
        string? problem = null, origin = null;
        if (slot.Reference.Length > 0)
        {
            var id = AssetPreviewResolver.Resolve(slot.Reference, slot.DocumentPath, slot.Aliases, materials.CatalogContains);
            var cooked = materials.Assets.Material(id, out problem);
            start = cooked?.Data;
            origin = slot.ReferenceFrom(NewFolder) ?? (cooked is null ? null : materials.SourceFrom(NewFolder, id, cooked.Name));
        }

        ImGui.SeparatorText(slot.Reference.Length == 0 ? "No material" : "As the model has it");
        if (start is null)
        {
            ImGui.TextWrapped(problem ?? "Loading...");
            return;
        }

        var editable = !slot.IsLive && (origin is not null || slot.Reference.Length == 0);
        var name = FreeName(slot, origin);
        ImGui.TextWrapped(slot.IsLive
            ? "Locked: this entity is on a server, which only knows published materials, and this one has no file to change. " +
              "Give its prefab or level another material and publish that."
            : editable
                ? $"The first change makes Materials/{name}{MaterialCooker.Suffix} from it, which this node then uses."
                : "The project has no source of this material, so it can only be looked at.");

        JsonObject source = origin is null ? [] : new JsonObject { ["base"] = origin };
        ImGui.BeginDisabled(!editable);
        var changed = RenderFields(NewFolder, source, start);
        ImGui.EndDisabled();
        if (changed is null || !editable) return;
        Try(() =>
        {
            var document = materials.Create(Path.Combine(NewFolder, name + MaterialCooker.Suffix), origin);
            document.Change($"{document.Name}: {changed}", source, changed);
            slot.AssignFile(document.FilePath);
            materials.Active = _followed = _recent = document;
        });
    }

    /// <summary>A name for a new material file that says where it comes from, such as cube-crate.</summary>
    private static string FreeName(MaterialSlot slot, string? origin)
    {
        const string part = "#material/";
        var at = origin?.IndexOf(part, StringComparison.OrdinalIgnoreCase) ?? -1;
        var name = at < 0 ? slot.Name : $"{Path.GetFileNameWithoutExtension(origin![..at])}-{origin[(at + part.Length)..].Trim()}";
        name = string.Join('-', name.ToLowerInvariant().Split([.. Path.GetInvalidFileNameChars(), ' '], StringSplitOptions.RemoveEmptyEntries));
        var free = name;
        for (var i = 2; File.Exists(Path.Combine(NewFolder, free + MaterialCooker.Suffix)); i++) free = $"{name}-{i}";
        return free;
    }

    private void RenderNew(MaterialLibrary materials, MaterialSlot slot)
    {
        ImGui.SetNextItemWidth(160);
        ImGui.InputTextWithHint("##new_material", "new-material", ref _newName, 64);
        ImGui.SameLine();
        var name = _newName.Trim();
        var path = Path.Combine(NewFolder, name + MaterialCooker.Suffix);
        ImGui.BeginDisabled(name.Length == 0 || name.AsSpan().ContainsAny(Path.GetInvalidFileNameChars()) || File.Exists(path));
        if (ImGui.Button("New from this"))
            Try(() =>
            {
                materials.Active = _followed = materials.Create(path, slot.ReferenceFrom(NewFolder));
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
                materials.SaveChanged();
                publisher.Publish(new SourceCookInput(document.FilePath));
            });
        ImGui.EndDisabled();

        if (materials.ProblemOf(document) is { } problem) Problem(problem);

        // A frame that only shows the material must not change it, so the fields work on a copy.
        var start = materials.BaseOf(document, out _) ?? MaterialCooker.Plain;
        var source = document.Source.DeepClone().AsObject();
        if (RenderFields(document.Directory, source, start) is { } changed)
            document.Change($"{document.Name}: {changed}", source, changed);
    }

    /// <returns>What was changed, or null.</returns>
    /// <param name="folder">What files in the source are relative to.</param>
    private string? RenderFields(string folder, JsonObject source, MaterialData start)
    {
        string? changed = null;
        Check("base", FileField(folder, source, "base", "Base", _materials));

        ImGui.SeparatorText("Surface");
        Check("baseColor", JsonFields.ColorAlpha(source, "baseColor", "Color", start.BaseColorFactor));
        Check("metallic", JsonFields.Slider(source, "metallic", "Metallic", start.MetallicFactor, 0, 1, "%.2f"));
        Check("roughness", JsonFields.Slider(source, "roughness", "Roughness", start.RoughnessFactor, 0, 1, "%.2f"));
        Check("retroreflection", JsonFields.Slider(source, "retroreflection", "Reflects back", start.Retroreflection, 0, 1, "%.2f"));
        Check("normalScale", JsonFields.Slider(source, "normalScale", "Normal strength", start.NormalScale, 0, 2, "%.2f"));
        Check("occlusionStrength", JsonFields.Slider(source, "occlusionStrength", "Occlusion", start.OcclusionStrength, 0, 1, "%.2f"));

        ImGui.SeparatorText("Layers");
        Check("clearcoat", JsonFields.Slider(source, "clearcoat", "Clear coat", start.Clearcoat, 0, 1, "%.2f"));
        Check("clearcoatRoughness", JsonFields.Slider(source, "clearcoatRoughness", "Coat roughness", start.ClearcoatRoughness, 0, 1, "%.2f"));
        Check("iridescence", JsonFields.Slider(source, "iridescence", "Thin film", start.Iridescence, 0, 1, "%.2f"));
        Check("filmThickness", JsonFields.Slider(source, "filmThickness", "Film in nm", start.FilmThickness, 100, 1500, "%.0f"));
        Check("filmVariation", JsonFields.Slider(source, "filmVariation", "Film variation", start.FilmVariation, 0, 1, "%.2f"));
        Check("sheen", JsonFields.Color(source, "sheen", "Sheen", start.Sheen));
        Check("sheenRoughness", JsonFields.Slider(source, "sheenRoughness", "Sheen roughness", start.SheenRoughness, 0, 1, "%.2f"));
        Check("strands", JsonFields.Slider(source, "strands", "Hair strands", start.Strands, 0, 1, "%.2f"));
        Check("subsurface", JsonFields.Color(source, "subsurface", "Light through it", start.Subsurface));
        Check("knit", JsonFields.Slider(source, "knit", "Knit", start.Knit, 0, 1, "%.2f"));
        ImGui.SetItemTooltip("How much of what is below the yarn covers where it isn't stretched; 0 isn't knit.");
        Check("underColor", JsonFields.Color(source, "underColor", "Below the knit", start.UnderColor));

        ImGui.SeparatorText("Pattern");
        Check("pattern", JsonFields.Choice(source, "pattern", "Pattern", start.Pattern));
        Check("patternScale", JsonFields.Drag(source, "patternScale", "Units per metre", start.PatternScale, 0.0001f, 0.000001f, 1000, "%.6f"));
        Check("wetness", JsonFields.Slider(source, "wetness", "Wetness", start.Wetness, 0, 1, "%.2f"));

        ImGui.SeparatorText("Glow");
        Check("emissive", JsonFields.Color(source, "emissive", "Color", start.EmissiveFactor));
        Check("emissiveStrength", JsonFields.Drag(source, "emissiveStrength", "Strength", start.EmissiveStrength, 0.05f, 0, 1000));

        ImGui.SeparatorText("Transparency");
        Check("alphaMode", JsonFields.Choice(source, "alphaMode", "Mode", start.AlphaMode));
        Check("alphaCutoff", JsonFields.Slider(source, "alphaCutoff", "Mask cutoff", start.AlphaCutoff, 0, 1, "%.2f"));
        Check("doubleSided", JsonFields.Checkbox(source, "doubleSided", "Double sided", start.DoubleSided));

        ImGui.SeparatorText("Textures");
        Texture("baseColorTexture", "Color", start.BaseColorTexture, TextureKind.Color);
        Texture("normalTexture", "Normal", start.NormalTexture, TextureKind.Normal);
        Texture("metallicRoughnessTexture", "Metallic (B), roughness (G)", start.MetallicRoughnessTexture, TextureKind.Data);
        Texture("occlusionTexture", "Occlusion (R)", start.OcclusionTexture, TextureKind.Data);
        Texture("emissiveTexture", "Glow", start.EmissiveTexture, TextureKind.Color);
        ImGui.TextDisabled("A model without UVs can't show textures.");
        return changed;

        void Check(string key, bool edited)
        {
            if (edited) changed = key;
        }

        void Texture(string key, string label, TextureRef inherited, TextureKind kind)
        {
            Check(key, FileField(folder, source, key, label, _pictures));
            if (source[key] is JsonValue value && value.TryGetValue<string>(out var file) && file.Length > 0 &&
                workspace.Materials!.Textures.StatusOf(AssetPreviewResolver.TextureId(file, Path.Combine(folder, "_"), kind)) is { } status)
                ImGui.TextDisabled(status);
            var none = source.ContainsKey(key) ? source[key]?.ToString() is not { Length: > 0 } : inherited.IsEmpty;
            if (none) return;
            var uvKey = key.Replace("Texture", "TexCoord", StringComparison.Ordinal);
            var uv = (i32)JsonFields.Number(source[uvKey], source.ContainsKey(key) ? 0 : inherited.TexCoord);
            ImGui.SameLine();
            if (ImGui.SmallButton($"UV{uv}##{uvKey}"))
            {
                source[uvKey] = 1 - uv;
                changed = uvKey;
            }

            ImGui.SetItemTooltip("Which UV set of the mesh the picture is laid out for: most use UV0,\nand some have a second one, such as for light or signs. Click to switch.");
            if (source.ContainsKey(key)) return;
            ImGui.SameLine();
            if (!ImGui.SmallButton($"Take out##{key}")) return;
            source[key] = "";
            changed = key;
        }
    }

    /// <summary>A file relative to the material: typed, picked, or dropped from the asset browser.</summary>
    private bool FileField(string folder, JsonObject source, string key, string label, ProjectFilePicker picker)
    {
        var type = key == "base" ? AssetType.Material : AssetType.Texture;
        var text = source[key] is JsonValue value && value.TryGetValue<string>(out var written) ? written : "";
        ImGui.SetNextItemWidth(180);
        var changed = ImGui.InputTextWithHint($"##{key}", source.ContainsKey(key) ? "none" : "from the base", ref text, 256);
        if (EditorDragDrop.TryAccept(type, out var dropped))
        {
            _failure = null;
            if (SourceOf(folder, dropped, type) is { } file) (text, changed) = (file, true);
            else _failure = "Only a material or picture of the project's files can go there; the dropped one isn't among them.";
        }

        ImGui.SameLine();
        if (picker.Button(key, out var picked, out var browse))
            (text, changed) = (Path.GetRelativePath(folder, picked).Replace('\\', '/'), true);
        if (browse) EditorDragDrop.PendingCatalogFilter = type;
        ImGui.SameLine();
        ImGui.TextUnformatted(label);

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

    /// <summary>A dropped asset as a material in <paramref name="folder"/> names it, or null if it has no source here.</summary>
    private string? SourceOf(string folder, string dropped, AssetType type)
    {
        if (AssetPreviewResolver.TryParseDirectId(dropped, out var id))
        {
            if (catalog.NameOf(id) is not { } name) return null;
            // The catalog calls a picture by its place in the folder it was cooked from.
            return type == AssetType.Material ? workspace.Materials?.SourceFrom(folder, id, name) : Relative(AssetPreviewResolver.SourceFile(name, null));
        }

        var known = type == AssetType.Material
            ? MaterialCooker.IsMaterial(dropped)
            : TextureExtensions.Any(extension => dropped.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
        return known ? Relative(Path.GetFullPath(Path.Combine(EditorPaths.FindContentRoot(), dropped))) : null;

        string? Relative(string file) => File.Exists(file) ? Path.GetRelativePath(folder, file).Replace('\\', '/') : null;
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
