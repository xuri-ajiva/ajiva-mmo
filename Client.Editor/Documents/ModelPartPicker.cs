using Client.Editor.Assets;
using Client.Editor.Workspace;
using Common.Assets;
using Hexa.NET.ImGui;
using Server.Common.Assets.Cooking;

namespace Client.Editor.Documents;

/// <summary>
/// Modal picker shown when a raw 3D model file (<c>.obj</c>, <c>.glb</c>, <c>.gltf</c>, <c>.fbx</c>) is dropped onto a
/// Mesh or Material field (or Shadow Viewport). Inspects the model asynchronously via <see cref="ModelImporter"/>,
/// lists its sub-meshes or materials, and optionally cooks &amp; publishes it so the real geometry renders immediately.
/// </summary>
internal sealed class ModelPartPicker(SourcePublisher publisher)
{
    private readonly Dictionary<string, (DateTime WriteUtc, ImportedModel Model)> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    private EditorDragDrop.ModelPickRequest? _active;
    private string _fullPath = "";
    private Task<ImportedModel>? _importTask;
    private ImportedModel? _model;
    private string? _error;
    private i32 _selectedIndex;
    private f32 _cookScale = 1f;
    private i32 _cookBc7Quality = 1;
    private bool _assignMaterial = true;
    private bool _openPopup;

    public static bool IsRawModelReference(string reference) =>
        !string.IsNullOrWhiteSpace(reference) &&
        !reference.Contains('#') &&
        ModelSources.IsModel(reference);

    public void Render(Func<AssetId, bool>? catalogContains)
    {
        if (EditorDragDrop.PendingModelPick is { } pending)
        {
            EditorDragDrop.PendingModelPick = null;
            BeginPick(pending);
        }

        if (_openPopup)
        {
            ImGui.OpenPopup("Select Part from Model");
            _openPopup = false;
        }

        var open = true;
        if (!ImGui.BeginPopupModal("Select Part from Model", ref open, ImGuiWindowFlags.AlwaysAutoResize))
            return;

        if (_active is null)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        PollImport();

        var fileName = Path.GetFileName(_fullPath);
        ImGui.Text($"Model: {fileName}");
        ImGui.TextDisabled(_fullPath);
        ImGui.Separator();

        if (_error is not null)
        {
            ImGui.TextColored(new System.Numerics.Vector4(1f, 0.35f, 0.35f, 1f), _error);
            if (ImGui.Button("Close"))
            {
                _active = null;
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
            return;
        }

        if (_model is null)
        {
            ImGui.TextDisabled($"Inspecting {fileName}...");
            if (ImGui.Button("Cancel"))
            {
                _active = null;
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
            return;
        }

        var pickingMaterial = _active.TargetType == AssetType.Material;
        var count = pickingMaterial ? _model.Materials.Count : _model.Meshes.Count;
        ImGui.TextDisabled($"{_model.Meshes.Count} mesh(es), {_model.Materials.Count} material(s)");

        if (count == 0)
        {
            ImGui.TextColored(new System.Numerics.Vector4(1f, 0.7f, 0.25f, 1f),
                pickingMaterial ? "This model contains no materials." : "This model contains no triangle meshes.");
            if (ImGui.Button("Close"))
            {
                _active = null;
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
            return;
        }

        _selectedIndex = Math.Clamp(_selectedIndex, 0, count - 1);

        if (ImGui.BeginChild("##model_parts", new System.Numerics.Vector2(440, 220), ImGuiChildFlags.Borders))
        {
            if (pickingMaterial)
            {
                for (var i = 0; i < _model.Materials.Count; i++)
                {
                    var mat = _model.Materials[i];
                    var label = $"[{i}] {mat.Name}###mp_{i}";
                    if (ImGui.Selectable(label, _selectedIndex == i))
                        _selectedIndex = i;
                }
            }
            else
            {
                for (var i = 0; i < _model.Meshes.Count; i++)
                {
                    var mesh = _model.Meshes[i];
                    var matIdx = i < _model.MeshMaterials.Count ? _model.MeshMaterials[i] : -1;
                    var matName = matIdx >= 0 && matIdx < _model.Materials.Count ? _model.Materials[matIdx].Name : "-";
                    var tris = mesh.Indices.Length / 3;
                    var label = $"[{i}] {mesh.Name}  ({mesh.Positions.Length:N0} verts, {tris:N0} tris, mat: {matName})###mp_{i}";
                    if (ImGui.Selectable(label, _selectedIndex == i))
                        _selectedIndex = i;
                }
            }
        }

        ImGui.EndChild();

        var partRef = BuildReference(_active, _fullPath, _model, _selectedIndex);
        string? autoMatRef = null;
        if (!pickingMaterial && _active.OnAutoMaterial is not null &&
            _selectedIndex < _model.MeshMaterials.Count)
        {
            var matIdx = _model.MeshMaterials[_selectedIndex];
            if (matIdx >= 0 && matIdx < _model.Materials.Count)
                autoMatRef = BuildMaterialReference(_active, _fullPath, _model.Materials[matIdx].Name);
        }

        var resolvedId = AssetPreviewResolver.Resolve(partRef, _active.DocumentFilePath, catalogContains: catalogContains);
        var inCatalog = catalogContains is not null && !resolvedId.IsEmpty && catalogContains(resolvedId);

        ImGui.TextDisabled($"Reference: {partRef}");
        if (autoMatRef is not null)
            ImGui.Checkbox($"Also assign material ({_model.Materials[_model.MeshMaterials[_selectedIndex]].Name})", ref _assignMaterial);

        if (inCatalog)
            ImGui.TextColored(new System.Numerics.Vector4(0.35f, 0.95f, 0.45f, 1f), "Status: Cooked in catalog");
        else
            ImGui.TextColored(new System.Numerics.Vector4(1.0f, 0.78f, 0.25f, 1f), "Status: Not yet cooked — use Cook & Select to publish");

        ImGui.DragFloat("Cook Scale", ref _cookScale, 0.01f, 0.001f, 100f);
        ImGui.SliderInt("BC7 Quality", ref _cookBc7Quality, 0, 4);
        ImGui.Separator();

        var active = _active;
        ImGui.BeginDisabled(!publisher.CanPublish);
        if (ImGui.Button("Cook & Select"))
        {
            var cookKey = ComputeCookKey(_fullPath);
            publisher.Publish(new SourceCookInput(_fullPath, Path.GetDirectoryName(_fullPath), cookKey, _cookScale, _cookBc7Quality));
            _active = null;
            if (_assignMaterial && autoMatRef is not null)
                active.OnAutoMaterial?.Invoke(autoMatRef);
            active.OnSelected(partRef);
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndDisabled();

        ImGui.SameLine();
        if (ImGui.Button("Select Only"))
        {
            _active = null;
            if (_assignMaterial && autoMatRef is not null)
                active.OnAutoMaterial?.Invoke(autoMatRef);
            active.OnSelected(partRef);
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
        {
            _active = null;
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }

    private void BeginPick(EditorDragDrop.ModelPickRequest req)
    {
        _active = req;
        _selectedIndex = 0;
        _cookScale = 1f;
        _cookBc7Quality = 1;
        _assignMaterial = true;
        _error = null;
        _model = null;
        _importTask = null;

        var resourcesRoot = EditorPaths.FindResourcesRoot();
        var candidate = Path.IsPathRooted(req.ModelReference)
            ? Path.GetFullPath(req.ModelReference)
            : Path.GetFullPath(Path.Combine(resourcesRoot, req.ModelReference));
        if (!File.Exists(candidate) && req.DocumentFilePath is not null && Path.GetDirectoryName(req.DocumentFilePath) is { } docDir)
        {
            var fromDoc = Path.GetFullPath(Path.Combine(docDir, req.ModelReference));
            if (File.Exists(fromDoc)) candidate = fromDoc;
        }

        _fullPath = candidate;
        _openPopup = true;

        if (!File.Exists(_fullPath))
        {
            _error = $"File not found: {_fullPath}";
            return;
        }

        var writeUtc = File.GetLastWriteTimeUtc(_fullPath);
        if (_cache.TryGetValue(_fullPath, out var cached) && cached.WriteUtc == writeUtc)
        {
            _model = cached.Model;
            return;
        }

        var pathCopy = _fullPath;
        _importTask = Task.Run(() => ModelImporter.Import(pathCopy));
    }

    private void PollImport()
    {
        if (_importTask is null || !_importTask.IsCompleted) return;
        var task = _importTask;
        _importTask = null;

        if (task.IsCompletedSuccessfully)
        {
            _model = task.Result;
            _cache[_fullPath] = (File.GetLastWriteTimeUtc(_fullPath), _model);
        }
        else
        {
            _error = task.Exception?.GetBaseException().Message ?? "Failed to import model.";
        }
    }

    private static string ResolveBaseDir(EditorDragDrop.ModelPickRequest req)
    {
        if (req.DocumentFilePath is not null && Path.GetDirectoryName(req.DocumentFilePath) is { } docDir)
            return docDir;
        if (!string.IsNullOrEmpty(req.DefaultDirectory))
            return req.DefaultDirectory;
        return EditorPaths.FindResourcesRoot();
    }

    private static string BuildMaterialReference(EditorDragDrop.ModelPickRequest req, string fullModelPath, string materialName)
    {
        var rel = Path.GetRelativePath(ResolveBaseDir(req), fullModelPath).Replace('\\', '/');
        return $"{rel}#material/{materialName}";
    }

    private static string BuildReference(EditorDragDrop.ModelPickRequest req, string fullModelPath, ImportedModel model, i32 index)
    {
        var rel = Path.GetRelativePath(ResolveBaseDir(req), fullModelPath).Replace('\\', '/');

        if (req.TargetType == AssetType.Material)
            return $"{rel}#material/{model.Materials[index].Name}";

        var meshName = model.Meshes[index].Name;
        var duplicateName = model.Meshes.Count(m => m.Name == meshName) > 1;
        return duplicateName || index > 0
            ? $"{rel}#mesh/{index}/{meshName}"
            : $"{rel}#mesh/{meshName}";
    }

    /// <summary>Computes the canonical <c>ModelCooker</c> key prefix relative to <c>Client/resources</c> (e.g. <c>props/dragon</c>).</summary>
    public static string ComputeCookKey(string fullModelPath)
    {
        var resourcesRoot = EditorPaths.FindResourcesRoot();
        var rel = Path.GetRelativePath(resourcesRoot, Path.GetFullPath(fullModelPath)).Replace('\\', '/');
        if (rel.StartsWith("..", StringComparison.Ordinal))
            return Path.GetFileNameWithoutExtension(fullModelPath).ToLowerInvariant();
        var dot = rel.LastIndexOf('.');
        if (dot > 0) rel = rel[..dot];
        return rel.ToLowerInvariant();
    }
}
