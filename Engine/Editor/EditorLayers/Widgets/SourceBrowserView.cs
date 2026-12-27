using System.Numerics;
using System.Text;
using Engine.Editor.Assets;
using Engine.Editor.Documents;
using Engine.Editor.Workspace;
using Engine.Common.Core.Assets;
using Hexa.NET.ImGui;
using Engine.Server.Core.Assets.Cooking;
using Engine.Server.Core.Assets.Cooking.Shapes;

namespace Engine.Editor.EditorLayers.Widgets;

/// <summary>
/// Source-folder tree + icon grid of the opened project (<see cref="EditorPaths"/>; <c>*.level.json</c>, <c>*.prefab.json</c>,
/// <c>*.material.json</c>, models, textures, sounds) with double-click open into Shadow Worlds, right-click Cook &amp; Publish, and drag-and-drop
/// payloads (<c>AJIVA_ASSET_REF</c>) for Inspector fields.
/// </summary>
internal sealed class SourceBrowserView(
    EditorDocumentManager documents,
    EditorSelection selection,
    SourcePublisher publisher)
{
    public const string DragDropPayloadType = "AJIVA_ASSET_REF";

    private static readonly string[] SupportedExtensions =
        [".level.json", ".prefab.json", MaterialCooker.Suffix, ShapeModels.Suffix, ".obj", ".glb", ".gltf", ".fbx", ".png", ".jpg", ".jpeg", ".tga",
        SoundCooker.WavSuffix, SoundCooker.SettingsSuffix];

    private string _projectName = "";
    private string _rootDir = "";
    private string _selectedDir = "";
    private string _filter = "";
    private f32 _tileSize = 84f;
    private string? _cookModalFile;
    private string _cookKey = "";
    private f32 _cookScale = 1f;
    private i32 _cookBc7Quality = 1;
    private bool _openCookModal;

    public void RenderContent()
    {
        if (EditorPaths.FindContentRoot() is var root && root != _rootDir)
            (_rootDir, _selectedDir, _projectName) = (root, root, EditorPaths.ProjectName());

        if (!Directory.Exists(_rootDir))
        {
            ImGui.TextDisabled($"Source folder not found: {_rootDir}");
            return;
        }

        ImGui.SetNextItemWidth(220);
        ImGui.InputTextWithHint("##src_filter", "Filter files...", ref _filter, 128);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(110);
        ImGui.SliderFloat("Tile", ref _tileSize, 56f, 128f, "%.0f px");

        if (ImGui.BeginChild("src_folders", new Vector2(MathF.Max(160, ImGui.GetContentRegionAvail().X * 0.24f), 0),
                ImGuiChildFlags.Borders | ImGuiChildFlags.ResizeX))
        {
            DrawFolderTree(_rootDir);
        }

        ImGui.EndChild();
        ImGui.SameLine();

        if (ImGui.BeginChild("src_grid", Vector2.Zero, ImGuiChildFlags.Borders))
            DrawFileGrid();

        ImGui.EndChild();
        DrawCookModal();
    }

    private void DrawFolderTree(string dir)
    {
        var name = dir == _rootDir ? _projectName : Path.GetFileName(dir);
        var subDirs = Directory.EnumerateDirectories(dir).OrderBy(d => d).ToArray();
        var flags = ImGuiTreeNodeFlags.OpenOnArrow | ImGuiTreeNodeFlags.SpanAvailWidth;
        if (dir == _rootDir) flags |= ImGuiTreeNodeFlags.DefaultOpen;
        if (subDirs.Length == 0) flags |= ImGuiTreeNodeFlags.Leaf;
        if (string.Equals(dir, _selectedDir, StringComparison.OrdinalIgnoreCase))
            flags |= ImGuiTreeNodeFlags.Selected;

        var open = ImGui.TreeNodeEx($"{name}###dir_{dir}", flags);
        if (ImGui.IsItemClicked())
            _selectedDir = dir;

        if (open)
        {
            foreach (var sub in subDirs)
                DrawFolderTree(sub);
            ImGui.TreePop();
        }
    }

    private void DrawFileGrid()
    {
        if (!Directory.Exists(_selectedDir)) return;

        var files = Directory.EnumerateFiles(_selectedDir)
            .Where(f => SupportedExtensions.Any(ext => f.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
            .Where(f => string.IsNullOrWhiteSpace(_filter) ||
                        Path.GetFileName(f).Contains(_filter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f)
            .ToArray();

        if (files.Length == 0)
        {
            ImGui.TextDisabled("No source assets in this folder.");
            return;
        }

        var availX = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
        var cellW = _tileSize + 14f;
        var cols = Math.Max(1, (i32)(availX / cellW));

        if (!ImGui.BeginTable("##src_grid_tbl", cols)) return;

        foreach (var file in files)
        {
            ImGui.TableNextColumn();
            var fileName = Path.GetFileName(file);
            var (badge, color) = Classify(fileName);

            ImGui.PushID(file);
            ImGui.PushStyleColor(ImGuiCol.Button, color);
            if (ImGui.Button($"{badge}\n{ShortName(fileName)}", new Vector2(_tileSize, _tileSize)))
            {
                var relKey = Path.GetRelativePath(_rootDir, file).Replace('\\', '/');
                selection.SelectAsset(AssetId.FromKey(relKey), relKey);
            }

            ImGui.PopStyleColor();

            if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                OpenFile(file);

            var rel = Path.GetRelativePath(_rootDir, file).Replace('\\', '/');
            var dragType = AssetTypeForFile(fileName);
            if (dragType == AssetType.Mesh)
                EditorDragDrop.BeginModelSource(rel, fileName);
            else
                EditorDragDrop.BeginSource(dragType, rel, fileName);

            if (ImGui.BeginPopupContextItem($"fctx_{fileName}"))
            {
                if (fileName.EndsWith(".prefab.json", StringComparison.OrdinalIgnoreCase) && ImGui.MenuItem("Open Prefab Editor"))
                    documents.OpenPrefab(file);
                if (fileName.EndsWith(".level.json", StringComparison.OrdinalIgnoreCase) && ImGui.MenuItem("Open Level Editor"))
                    documents.OpenLevel(file);
                if (dragType == AssetType.Material && ImGui.MenuItem("Open Material Editor"))
                    documents.OpenMaterial(file);
                if (dragType == AssetType.Mesh)
                {
                    if (ImGui.MenuItem("Create Prefab from Model"))
                        documents.CreatePrefabFromModel(file);
                    if (ImGui.MenuItem("Create Level from Model"))
                        documents.CreateLevelFromModel(file);
                }

                if (ImGui.MenuItem("Cook & Publish...", string.Empty, false, publisher.CanPublish))
                {
                    _cookModalFile = file;
                    _cookKey = dragType == AssetType.Mesh
                        ? ModelPartPicker.ComputeCookKey(file)
                        : Path.GetFileNameWithoutExtension(fileName)
                            .Replace(".prefab", "", StringComparison.OrdinalIgnoreCase)
                            .Replace(".level", "", StringComparison.OrdinalIgnoreCase);
                    _cookScale = 1f;
                    _cookBc7Quality = 1;
                    _openCookModal = true;
                }

                ImGui.EndPopup();
            }

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(fileName);

            ImGui.PopID();
        }

        ImGui.EndTable();
    }

    private void OpenFile(string file)
    {
        if (file.EndsWith(".prefab.json", StringComparison.OrdinalIgnoreCase))
            documents.OpenPrefab(file);
        else if (file.EndsWith(".level.json", StringComparison.OrdinalIgnoreCase))
            documents.OpenLevel(file);
        else if (MaterialCooker.IsMaterial(file))
            documents.OpenMaterial(file);
    }

    private void DrawCookModal()
    {
        if (_openCookModal)
        {
            ImGui.OpenPopup("Cook & Publish Asset");
            _openCookModal = false;
        }

        var open = true;
        if (!ImGui.BeginPopupModal("Cook & Publish Asset", ref open, ImGuiWindowFlags.AlwaysAutoResize))
            return;

        if (_cookModalFile is not null)
        {
            ImGui.Text($"Source: {Path.GetFileName(_cookModalFile)}");
            ImGui.InputText("Catalog Key", ref _cookKey, 128);
            ImGui.DragFloat("Model Scale", ref _cookScale, 0.01f, 0.001f, 100f);
            ImGui.SliderInt("BC7 Quality", ref _cookBc7Quality, 0, 4);
            ImGui.Separator();

            ImGui.BeginDisabled(string.IsNullOrWhiteSpace(_cookKey) || !publisher.CanPublish);
            if (ImGui.Button("Cook & Publish"))
            {
                publisher.Publish(new SourceCookInput(_cookModalFile, Key: _cookKey.Trim(), Scale: _cookScale,
                    Bc7UberLevel: _cookBc7Quality));
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndDisabled();
            ImGui.SameLine();
            if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }

    private static AssetType AssetTypeForFile(string fileName)
    {
        if (fileName.EndsWith(".level.json", StringComparison.OrdinalIgnoreCase)) return AssetType.Level;
        if (fileName.EndsWith(".prefab.json", StringComparison.OrdinalIgnoreCase)) return AssetType.Prefab;
        if (MaterialCooker.IsMaterial(fileName)) return AssetType.Material;
        if (SoundCooker.IsSound(fileName)) return AssetType.Sound;
        if (ShapeModels.IsShape(fileName) || fileName.EndsWith(".obj", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".glb", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase))
            return AssetType.Mesh;
        return AssetType.Texture;
    }

    private static (string Badge, Vector4 Color) Classify(string fileName)
    {
        if (fileName.EndsWith(".level.json", StringComparison.OrdinalIgnoreCase))
            return ("[LVL]", new Vector4(0.20f, 0.45f, 0.70f, 0.85f));
        if (fileName.EndsWith(".prefab.json", StringComparison.OrdinalIgnoreCase))
            return ("[PFB]", new Vector4(0.25f, 0.58f, 0.42f, 0.85f));
        if (MaterialCooker.IsMaterial(fileName))
            return ("[MAT]", new Vector4(0.62f, 0.32f, 0.38f, 0.85f));
        if (SoundCooker.IsSound(fileName))
            return ("[SND]", new Vector4(0.24f, 0.55f, 0.60f, 0.85f));
        if (ShapeModels.IsShape(fileName) || fileName.EndsWith(".obj", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".glb", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase))
            return ("[3D]", new Vector4(0.55f, 0.38f, 0.22f, 0.85f));
        return ("[TEX]", new Vector4(0.48f, 0.28f, 0.58f, 0.85f));
    }

    private static string ShortName(string name) =>
        name.Length <= 11 ? name : name[..10] + "…";

    /// <summary>Accepts a dropped asset reference string on the previous ImGui item.</summary>
    public static bool TryAcceptDrop(out string droppedRef)
    {
        droppedRef = "";
        if (!ImGui.BeginDragDropTarget()) return false;
        var accepted = false;
        unsafe
        {
            var payload = ImGui.AcceptDragDropPayload(DragDropPayloadType);
            if (!payload.IsNull && payload.Data != null && payload.DataSize > 0)
            {
                droppedRef = Encoding.UTF8.GetString((byte*)payload.Data, payload.DataSize);
                accepted = true;
            }
        }

        ImGui.EndDragDropTarget();
        return accepted;
    }
}
