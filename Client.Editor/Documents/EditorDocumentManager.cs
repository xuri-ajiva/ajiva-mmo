using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Client.Editor.Assets;
using Client.Editor.EditorLayers.Widgets;
using Client.Editor.Management;
using Client.Editor.Workspace;
using Client.Renderer;
using Common.Assets;
using Common.Ecs;
using Hexa.NET.ImGui;
using Server.Common.Assets.Cooking;

namespace Client.Editor.Documents;

/// <summary>
/// Manages open <see cref="PrefabDocument"/> and <see cref="LevelDocument"/> tabs bound to Shadow
/// <see cref="RenderWorld"/>s, wiring the File menu, Scene Tree, Inspector, Gizmos, Save As, tag validation,
/// Viewport drag-and-drop, and Save/Cook &amp; Publish.
/// </summary>
internal sealed class EditorDocumentManager : IEditorWidget
{
    private const string TreeNodeDragPayload = "AJIVA_PREFAB_NODE_IDX";
    private static readonly Vector4 ProblemColor = new(1f, 0.45f, 0.35f, 1f);

    private readonly EditorWorkspace _workspace;
    private readonly SourcePublisher _publisher;
    private readonly ManagementClient _management;
    private readonly AssetBrowserWidgets _browser;
    private readonly ModelPartPicker _modelPicker;
    private readonly Dictionary<RenderWorld, (PrefabDocument Doc, PrefabShadowSync Sync)> _prefabs = [];
    private readonly Dictionary<RenderWorld, (LevelDocument Doc, LevelShadowSync Sync)> _levels = [];
    private u64 _lastCatalogRevision;
    private i32? _previewVersion;
    private string _dragMergeKey = "";
    private Vector3 _dragStartPos;
    private Quaternion _dragStartRot;
    private Vector3 _dragStartScale;
    private bool _draggingNode;
    private string _newTagInput = "";
    private bool _openSaveAsModal;
    private string _saveAsName = "";
    private bool _openLiveSpawnModal;
    private string _liveSpawnRef = "";
    private Vector3 _liveSpawnPos;
    private string? _liveSpawnProblem;
    private string _newAliasKey = "";
    private string _newAliasPath = "";

    public EditorDocumentManager(
        EditorWorkspace workspace,
        SceneTreePanel sceneTree,
        InspectorPanel inspector,
        SourcePublisher publisher,
        ManagementClient management,
        AssetBrowserWidgets browser)
    {
        _workspace = workspace;
        _publisher = publisher;
        _management = management;
        _browser = browser;
        _modelPicker = new ModelPartPicker(publisher);

        sceneTree.RenderShadowTree = RenderShadowTree;
        inspector.RenderDocumentInspector = RenderDocumentInspector;
        workspace.TryGetDocumentTransform = TryGetDocumentTransform;
        workspace.ApplyDocumentTransform = ApplyDocumentTransform;
        workspace.PreviewOf = PreviewOf;
        workspace.RenderDocumentToolbar = RenderToolbar;
        workspace.OnViewportAssetDropped = OnViewportAssetDropped;
        workspace.WorldClosed += OnWorldClosed;
    }

    private void SyncPrefab(PrefabDocument doc, PrefabShadowSync sync, RenderWorld world) =>
        sync.Sync(doc, _browser.ContainsAsset);

    private void SyncLevel(LevelDocument doc, LevelShadowSync sync, RenderWorld world) =>
        sync.Sync(doc, _browser.ContainsAsset);

    private void OnWorldClosed(RenderWorld world)
    {
        _prefabs.Remove(world);
        _levels.Remove(world);
    }

    private void RenderToolbar(RenderWorld world)
    {
        if (!_levels.TryGetValue(world, out var level)) return;
        ImGui.SameLine();
        var zonesApply = level.Sync.ZonesApply;
        if (ImGui.Checkbox("Zones", ref zonesApply))
        {
            level.Sync.ZonesApply = zonesApply;
            SyncLevel(level.Doc, level.Sync, world);
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Mood zones change the picture while the camera is in them");
        ImGui.SameLine();
        ImGui.TextDisabled(level.Sync.DescribeVolumesAt(world.Camera.View.Position));
    }

    private IDocumentPreview? PreviewOf(RenderWorld world)
    {
        if (_prefabs.TryGetValue(world, out var prefab)) return prefab.Sync;
        return _levels.TryGetValue(world, out var level) ? level.Sync : null;
    }

    public void OpenPrefab(string filePath)
    {
        var full = Path.GetFullPath(filePath);
        foreach (var (w, entry) in _prefabs)
        {
            if (string.Equals(entry.Doc.FilePath, full, StringComparison.OrdinalIgnoreCase))
            {
                _workspace.SelectWorld(w);
                return;
            }
        }

        var doc = PrefabDocument.Load(full);
        AttachPrefab(doc);
    }

    public void NewPrefab() => AttachPrefab(PrefabDocument.CreateEmpty());

    public void CreatePrefabFromModel(string modelFilePath)
    {
        var propsDir = Path.Combine(EditorPaths.FindResourcesRoot(), "Props");
        var rel = Path.GetRelativePath(propsDir, Path.GetFullPath(modelFilePath)).Replace('\\', '/');
        var baseName = Path.GetFileNameWithoutExtension(modelFilePath);
        var doc = PrefabDocument.CreateEmpty();
        doc.Nodes[0].Name = baseName;
        doc.Nodes[0].Components["Renderable"] = new JsonObject
        {
            ["Mesh"] = $"{rel}#mesh/{baseName}",
            ["Material"] = "",
        };
        AttachPrefab(doc);
    }

    public void CreateLevelFromModel(string modelFilePath)
    {
        var levelsDir = Path.Combine(EditorPaths.FindResourcesRoot(), "Levels");
        var rel = Path.GetRelativePath(levelsDir, Path.GetFullPath(modelFilePath)).Replace('\\', '/');
        var baseName = Path.GetFileNameWithoutExtension(modelFilePath);
        var doc = LevelDocument.CreateEmpty();
        doc.Assets[baseName] = rel;
        doc.Nodes.Add(new LevelNode
        {
            Name = baseName,
            Model = $"@{baseName}",
            Channels = "solid",
        });
        AttachLevel(doc);
    }

    public void OpenLevel(string filePath)
    {
        var full = Path.GetFullPath(filePath);
        foreach (var (w, entry) in _levels)
        {
            if (string.Equals(entry.Doc.FilePath, full, StringComparison.OrdinalIgnoreCase))
            {
                _workspace.SelectWorld(w);
                return;
            }
        }

        var doc = LevelDocument.Load(full);
        AttachLevel(doc);
    }

    public void NewLevel() => AttachLevel(LevelDocument.CreateEmpty());

    private void AttachLevel(LevelDocument doc)
    {
        LevelShadowSync sync = null!;
        var shadow = _workspace.CreateShadowWorld(doc.DisplayName,
            preview: world => sync = new LevelShadowSync(world, _workspace.Assets));
        SyncLevel(doc, sync, shadow);
        _levels[shadow] = (doc, sync);
        if (doc.Nodes.Count > 0)
            _workspace.Selection.SelectDocumentNode(shadow, doc.Nodes[0].Id);
    }

    private void AttachPrefab(PrefabDocument doc)
    {
        PrefabShadowSync sync = null!;
        var shadow = _workspace.CreateShadowWorld(doc.DisplayName, preview: world => sync = new PrefabShadowSync(world));
        SyncPrefab(doc, sync, shadow);
        _prefabs[shadow] = (doc, sync);
        if (doc.Nodes.Count > 0)
            _workspace.Selection.SelectDocumentNode(shadow, doc.Nodes[0].Id);
    }

    public void RenderMenu()
    {
        if (!ImGui.BeginMenu("File")) return;

        if (ImGui.MenuItem("New Prefab"))
            NewPrefab();

        if (ImGui.MenuItem("New Level"))
            NewLevel();

        if (ImGui.BeginMenu("Open Prefab"))
        {
            var roots = FindResourceFiles("*.prefab.json");
            if (roots.Count == 0)
                ImGui.TextDisabled("No *.prefab.json found in Client/resources");
            foreach (var file in roots)
            {
                if (ImGui.MenuItem(Path.GetRelativePath(Directory.GetCurrentDirectory(), file)))
                    OpenPrefab(file);
            }

            ImGui.EndMenu();
        }

        if (ImGui.BeginMenu("Open Level"))
        {
            var roots = FindResourceFiles("*.level.json");
            if (roots.Count == 0)
                ImGui.TextDisabled("No *.level.json found in Client/resources");
            foreach (var file in roots)
            {
                if (ImGui.MenuItem(Path.GetRelativePath(Directory.GetCurrentDirectory(), file)))
                    OpenLevel(file);
            }

            ImGui.EndMenu();
        }

        var hasDoc = _prefabs.ContainsKey(_workspace.ActiveWorld) || _levels.ContainsKey(_workspace.ActiveWorld);
        var hasPath = (_prefabs.TryGetValue(_workspace.ActiveWorld, out var activePrefab) && activePrefab.Doc.FilePath is not null)
                      || (_levels.TryGetValue(_workspace.ActiveWorld, out var activeLevel) && activeLevel.Doc.FilePath is not null);
        ImGui.Separator();
        if (ImGui.MenuItem("Save", "Ctrl+S", false, hasDoc))
            SaveOrSaveAsActive();
        if (ImGui.MenuItem("Save As...", string.Empty, false, hasDoc))
            RequestSaveAs();

        if (ImGui.MenuItem("Cook & Publish", string.Empty, false, hasPath && _publisher.CanPublish))
            CookAndPublishActive();

        ImGui.EndMenu();
    }

    public void Render()
    {
        if (PreviewOf(_workspace.ActiveWorld) is { } preview)
            preview.SelectedNode = ReferenceEquals(_workspace.Selection.DocumentWorld, _workspace.ActiveWorld)
                ? _workspace.Selection.DocumentNodeId
                : null;

        _browser.PollCatalogBackground();
        if (_browser.CatalogRevision != _lastCatalogRevision)
        {
            _lastCatalogRevision = _browser.CatalogRevision;
            _workspace.Assets?.Refresh();
            foreach (var (w, (doc, sync)) in _prefabs) SyncPrefab(doc, sync, w);
            foreach (var (_, sync) in _levels.Values) sync.ForgetPrefabs();
            _previewVersion = null;
        }

        // Models arrive in the background, and a level shows what is there.
        if (_workspace.Assets is { } assets && _previewVersion != assets.Version)
        {
            _previewVersion = assets.Version;
            foreach (var (w, (doc, sync)) in _levels) SyncLevel(doc, sync, w);
        }

        var io = ImGui.GetIO();
        if (io.KeyCtrl && !io.WantTextInput && ImGui.IsKeyPressed(ImGuiKey.S))
            SaveOrSaveAsActive();

        DrawSaveAsModal();
        DrawLiveSpawnModal();
        _modelPicker.Render(_browser.ContainsAsset);
    }

    private void SaveOrSaveAsActive()
    {
        if (_prefabs.TryGetValue(_workspace.ActiveWorld, out var p))
        {
            if (p.Doc.FilePath is null) RequestSaveAs();
            else SaveActive();
        }
        else if (_levels.TryGetValue(_workspace.ActiveWorld, out var l))
        {
            if (l.Doc.FilePath is null) RequestSaveAs();
            else SaveActive();
        }
    }

    private void RequestSaveAs()
    {
        if (_prefabs.TryGetValue(_workspace.ActiveWorld, out var p))
            _saveAsName = Path.GetFileNameWithoutExtension(p.Doc.DisplayName).Replace(".prefab", "", StringComparison.OrdinalIgnoreCase);
        else if (_levels.TryGetValue(_workspace.ActiveWorld, out var l))
            _saveAsName = Path.GetFileNameWithoutExtension(l.Doc.DisplayName).Replace(".level", "", StringComparison.OrdinalIgnoreCase);
        _openSaveAsModal = true;
    }

    private void DrawSaveAsModal()
    {
        if (_openSaveAsModal)
        {
            ImGui.OpenPopup("Save Document As");
            _openSaveAsModal = false;
        }

        var open = true;
        if (!ImGui.BeginPopupModal("Save Document As", ref open, ImGuiWindowFlags.AlwaysAutoResize))
            return;

        var isPrefab = _prefabs.ContainsKey(_workspace.ActiveWorld);
        var folder = Path.Combine(EditorPaths.FindResourcesRoot(), isPrefab ? "Props" : "Levels");
        var ext = isPrefab ? ".prefab.json" : ".level.json";

        ImGui.Text($"Folder: {folder}");
        ImGui.InputText("Name", ref _saveAsName, 128);
        ImGui.TextDisabled($"File: {_saveAsName.Trim()}{ext}");
        ImGui.Separator();

        ImGui.BeginDisabled(string.IsNullOrWhiteSpace(_saveAsName));
        if (ImGui.Button("Save"))
        {
            var path = Path.Combine(folder, _saveAsName.Trim() + ext);
            if (_prefabs.TryGetValue(_workspace.ActiveWorld, out var p))
            {
                p.Doc.Save(path);
                _workspace.ActiveWorld.Name = p.Doc.DisplayName;
                SyncPrefab(p.Doc, p.Sync, _workspace.ActiveWorld);
            }
            else if (_levels.TryGetValue(_workspace.ActiveWorld, out var l))
            {
                l.Doc.Save(path);
                _workspace.ActiveWorld.Name = l.Doc.DisplayName;
                SyncLevel(l.Doc, l.Sync, _workspace.ActiveWorld);
            }

            ImGui.CloseCurrentPopup();
        }

        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    private void DrawLiveSpawnModal()
    {
        if (_openLiveSpawnModal)
        {
            ImGui.OpenPopup("Spawn Prefab in Live World");
            _liveSpawnProblem = null;
            _openLiveSpawnModal = false;
        }

        var open = true;
        if (!ImGui.BeginPopupModal("Spawn Prefab in Live World", ref open, ImGuiWindowFlags.AlwaysAutoResize))
            return;

        ImGui.Text($"Prefab: {_liveSpawnRef}");
        ImGui.DragFloat3("Position", ref _liveSpawnPos, 0.25f);
        ImGui.TextDisabled($"Connected workers: {_management.Servers.Count}");
        if (_liveSpawnProblem is not null) ImGui.TextColored(ProblemColor, _liveSpawnProblem);
        ImGui.Separator();

        if (ImGui.Button("Spawn"))
        {
            AssetId id;
            if (AssetPreviewResolver.TryParseDirectId(_liveSpawnRef, out var directId))
            {
                id = directId;
            }
            else if (_liveSpawnRef.Contains("/prefab", StringComparison.OrdinalIgnoreCase))
            {
                id = AssetId.FromKey(_liveSpawnRef.Trim());
            }
            else
            {
                var key = Path.GetFileName(_liveSpawnRef)
                    .Replace(".prefab.json", "", StringComparison.OrdinalIgnoreCase)
                    .ToLowerInvariant();
                id = AssetId.FromKey($"{key}/prefab");
            }

            _liveSpawnProblem = _management.SpawnAt(id, revision: 0, _liveSpawnPos);
            if (_liveSpawnProblem is null) ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    private void OnViewportAssetDropped(RenderWorld world, AssetType type, string reference, Vector3 worldPos)
    {
        if (world.IsLive)
        {
            if (type == AssetType.Prefab)
            {
                _liveSpawnRef = reference;
                _liveSpawnPos = worldPos;
                _openLiveSpawnModal = true;
            }

            return;
        }

        if (_prefabs.TryGetValue(world, out var p))
        {
            string? pickedAutoMat = null;
            void PlacePrefabMesh(string meshRef)
            {
                var node = p.Doc.AddNode(-1, Path.GetFileNameWithoutExtension(reference));
                p.Doc.SetLocalTransform(node, worldPos, Quaternion.Identity, Vector3.One);
                if (type == AssetType.Mesh)
                    node.Components["Renderable"] = new JsonObject { ["Mesh"] = meshRef, ["Material"] = pickedAutoMat ?? "" };
                SyncPrefab(p.Doc, p.Sync, world);
                _workspace.Selection.SelectDocumentNode(world, node.Id);
                world.Name = p.Doc.DisplayName + "*";
            }

            if (type == AssetType.Mesh && ModelPartPicker.IsRawModelReference(reference))
            {
                var propsDir = Path.Combine(EditorPaths.FindResourcesRoot(), "Props");
                EditorDragDrop.PendingModelPick = new(reference, AssetType.Mesh, p.Doc.FilePath, propsDir,
                    PlacePrefabMesh, matRef => pickedAutoMat = matRef);
            }
            else
                PlacePrefabMesh(reference);
        }
        else if (_levels.TryGetValue(world, out var l))
        {
            string? pickedAutoMat = null;
            void PlaceLevelNode(string assetRef)
            {
                var node = l.Doc.AddNode(null, Path.GetFileNameWithoutExtension(reference));
                node.Position = worldPos;
                if (type == AssetType.Prefab) node.Prefab = assetRef;
                else
                {
                    node.Mesh = assetRef;
                    if (!string.IsNullOrEmpty(pickedAutoMat)) node.Material = pickedAutoMat;
                }

                SyncLevel(l.Doc, l.Sync, world);
                _workspace.Selection.SelectDocumentNode(world, node.Id);
                world.Name = l.Doc.DisplayName + "*";
            }

            if (type == AssetType.Mesh && ModelPartPicker.IsRawModelReference(reference))
            {
                var levelsDir = Path.Combine(EditorPaths.FindResourcesRoot(), "Levels");
                EditorDragDrop.PendingModelPick = new(reference, AssetType.Mesh, l.Doc.FilePath, levelsDir,
                    PlaceLevelNode, matRef => pickedAutoMat = matRef);
            }
            else
                PlaceLevelNode(reference);
        }
    }

    private void SaveActive()
    {
        if (_prefabs.TryGetValue(_workspace.ActiveWorld, out var active) && active.Doc.FilePath is not null)
        {
            active.Doc.Save();
            _workspace.ActiveWorld.Name = active.Doc.DisplayName;
        }
        else if (_levels.TryGetValue(_workspace.ActiveWorld, out var lvl) && lvl.Doc.FilePath is not null)
        {
            lvl.Doc.Save();
            _workspace.ActiveWorld.Name = lvl.Doc.DisplayName;
        }
    }

    private void CookAndPublishActive()
    {
        if (_prefabs.TryGetValue(_workspace.ActiveWorld, out var active) && active.Doc.FilePath is not null)
        {
            active.Doc.Save();
            _workspace.ActiveWorld.Name = active.Doc.DisplayName;
            var key = Path.GetFileName(active.Doc.FilePath).Replace(".prefab.json", "", StringComparison.OrdinalIgnoreCase);
            _publisher.Publish(new SourceCookInput(active.Doc.FilePath, Path.GetDirectoryName(active.Doc.FilePath), key, 1f, 1));
        }
        else if (_levels.TryGetValue(_workspace.ActiveWorld, out var lvl) && lvl.Doc.FilePath is not null)
        {
            lvl.Doc.Save();
            _workspace.ActiveWorld.Name = lvl.Doc.DisplayName;
            var key = Path.GetFileName(lvl.Doc.FilePath).Replace(".level.json", "", StringComparison.OrdinalIgnoreCase);
            _publisher.Publish(new SourceCookInput(lvl.Doc.FilePath, Path.GetDirectoryName(lvl.Doc.FilePath), key, 1f, 1));
        }
    }

    private void RenderShadowTree(RenderWorld world, string filter)
    {
        if (_levels.TryGetValue(world, out var lvlEntry))
        {
            RenderLevelTree(world, lvlEntry.Doc, lvlEntry.Sync, filter);
            return;
        }

        if (!_prefabs.TryGetValue(world, out var entry)) return;
        var (doc, sync) = entry;

        if (ImGui.SmallButton("+ Root"))
        {
            var added = doc.AddNode(-1);
            SyncPrefab(doc, sync, world);
            _workspace.Selection.SelectDocumentNode(world, added.Id);
        }

        ImGui.SameLine();
        if (ImGui.SmallButton(doc.Dirty ? "Save*" : "Save"))
            SaveOrSaveAsActive();

        if (doc.FilePath is not null && _publisher.CanPublish)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("Cook & Publish"))
                CookAndPublishActive();
        }

        if (doc.FilePath is not null && _management.Servers.Count > 0)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("Spawn Live"))
            {
                _liveSpawnRef = Path.GetFileName(doc.FilePath);
                var view = _workspace.LiveWorld.Camera.View;
                _liveSpawnPos = view.Position + view.Rays.Forward * 5;
                _openLiveSpawnModal = true;
            }
        }

        ImGui.Separator();
        for (var i = 0; i < doc.Nodes.Count; i++)
        {
            if (doc.Nodes[i].Parent < 0)
                DrawPrefabSubtree(world, doc, sync, i, filter);
        }
    }

    private void DrawPrefabSubtree(RenderWorld world, PrefabDocument doc, PrefabShadowSync sync, i32 index, string filter)
    {
        var node = doc.Nodes[index];
        var children = new List<i32>();
        for (var i = 0; i < doc.Nodes.Count; i++)
            if (doc.Nodes[i].Parent == index) children.Add(i);

        var flags = ImGuiTreeNodeFlags.OpenOnArrow | ImGuiTreeNodeFlags.SpanAvailWidth | ImGuiTreeNodeFlags.DefaultOpen;
        if (children.Count == 0) flags |= ImGuiTreeNodeFlags.Leaf;
        if (_workspace.Selection.Kind == SelectionKind.DocumentNode &&
            ReferenceEquals(_workspace.Selection.DocumentWorld, world) &&
            _workspace.Selection.DocumentNodeId == node.Id)
            flags |= ImGuiTreeNodeFlags.Selected;

        var open = ImGui.TreeNodeEx($"{node.Name}###pnode_{node.Id}", flags);
        if (ImGui.IsItemClicked())
            _workspace.Selection.SelectDocumentNode(world, node.Id);

        if (ImGui.BeginDragDropSource())
        {
            unsafe { ImGui.SetDragDropPayload(TreeNodeDragPayload, &index, sizeof(i32)); }
            ImGui.Text($"Reparent {node.Name}");
            ImGui.EndDragDropSource();
        }

        if (ImGui.BeginDragDropTarget())
        {
            unsafe
            {
                var payload = ImGui.AcceptDragDropPayload(TreeNodeDragPayload);
                if (!payload.IsNull && payload.Data != null && payload.DataSize == sizeof(i32))
                {
                    var dragged = *(i32*)payload.Data;
                    if (doc.ReparentNode(dragged, index))
                        SyncPrefab(doc, sync, world);
                }
            }

            ImGui.EndDragDropTarget();
        }

        if (ImGui.BeginPopupContextItem($"ctx_{node.Id}"))
        {
            if (ImGui.MenuItem("Add Child"))
            {
                var child = doc.AddNode(index);
                SyncPrefab(doc, sync, world);
                _workspace.Selection.SelectDocumentNode(world, child.Id);
            }

            if (ImGui.MenuItem("Duplicate"))
            {
                if (doc.DuplicateNode(index) is { } copy)
                {
                    SyncPrefab(doc, sync, world);
                    _workspace.Selection.SelectDocumentNode(world, copy.Id);
                }
            }

            if (ImGui.MenuItem("Delete"))
            {
                doc.DeleteNode(index);
                SyncPrefab(doc, sync, world);
                _workspace.Selection.Clear();
            }

            ImGui.EndPopup();
        }

        if (open)
        {
            foreach (var child in children)
                DrawPrefabSubtree(world, doc, sync, child, filter);
            ImGui.TreePop();
        }
    }

    private void RenderDocumentInspector(RenderWorld world, string nodeId)
    {
        if (_levels.TryGetValue(world, out var lvlEntry))
        {
            RenderLevelInspector(world, lvlEntry.Doc, lvlEntry.Sync, nodeId);
            return;
        }

        if (!_prefabs.TryGetValue(world, out var entry)) return;
        var (doc, sync) = entry;
        var idx = doc.IndexOf(nodeId);
        if (idx < 0)
        {
            ImGui.TextDisabled("Selected node no longer exists.");
            return;
        }

        var node = doc.Nodes[idx];
        var name = node.Name;
        if (ImGui.InputText("Name", ref name, 128))
            node.Name = name;

        ImGui.SeparatorText("Local Transform");
        var (pos, rot, scale) = PrefabDocument.GetLocalTransform(node);
        var euler = ComponentInspector.ToEulerDegrees(rot);
        var changed = false;
        if (ImGui.DragFloat3("Position", ref pos, 0.05f)) changed = true;
        if (ImGui.DragFloat3("Rotation", ref euler, 0.5f))
        {
            rot = ComponentInspector.FromEulerDegrees(euler);
            changed = true;
        }

        if (ImGui.DragFloat3("Scale", ref scale, 0.05f)) changed = true;

        if (changed)
        {
            var prev = PrefabDocument.GetLocalTransform(node);
            var nextPos = pos;
            var nextRot = rot;
            var nextScale = scale;
            _workspace.Undo.Push(new DelegateCommand(
                $"Transform {node.Name}",
                () => { doc.SetLocalTransform(node, nextPos, nextRot, nextScale); SyncPrefab(doc, sync, world); },
                () => { doc.SetLocalTransform(node, prev.Position, prev.Rotation, prev.Scale); SyncPrefab(doc, sync, world); },
                mergeKey: $"xf_{node.Id}"));
            world.Name = doc.DisplayName + (doc.Dirty ? "*" : "");
        }

        ImGui.SeparatorText("Components");
        if (ComponentInspector.Draw(node, doc.FilePath, () =>
            {
                doc.Dirty = true;
                world.Name = doc.DisplayName + "*";
                SyncPrefab(doc, sync, world);
            }))
        {
            doc.Dirty = true;
            world.Name = doc.DisplayName + "*";
            SyncPrefab(doc, sync, world);
        }
    }

    private (Vector3 Position, Quaternion Rotation, Vector3 Scale)? TryGetDocumentTransform(RenderWorld world, string nodeId)
    {
        if (_levels.TryGetValue(world, out var lvlEntry))
            return lvlEntry.Doc.ComputeWorldTransform(nodeId);
        if (!_prefabs.TryGetValue(world, out var entry)) return null;
        var idx = entry.Doc.IndexOf(nodeId);
        return idx < 0 ? null : entry.Doc.ComputeWorldTransform(idx);
    }

    private void ApplyDocumentTransform(RenderWorld world, string nodeId, Vector3 pos, Quaternion rot, Vector3 scale, bool dragEnded)
    {
        if (_levels.TryGetValue(world, out var lvlEntry))
        {
            ApplyLevelTransform(world, lvlEntry.Doc, lvlEntry.Sync, nodeId, pos, rot, scale, dragEnded);
            return;
        }

        if (!_prefabs.TryGetValue(world, out var entry)) return;
        var (doc, sync) = entry;
        var idx = doc.IndexOf(nodeId);
        if (idx < 0) return;
        var node = doc.Nodes[idx];

        if (!_draggingNode)
        {
            _draggingNode = true;
            _dragMergeKey = $"gizmo_{node.Id}_{Guid.NewGuid():N}";
            (_dragStartPos, _dragStartRot, _dragStartScale) = PrefabDocument.GetLocalTransform(node);
        }

        // Convert world transform back to local when parented; scale isn't inherited.
        var localPos = pos;
        var localRot = rot;
        if (node.Parent >= 0 && node.Parent < doc.Nodes.Count)
        {
            var (pp, pr, _) = doc.ComputeWorldTransform(node.Parent);
            var invPr = Quaternion.Inverse(pr);
            localPos = Vector3.Transform(pos - pp, invPr);
            localRot = Quaternion.Normalize(invPr * rot);
        }

        var startP = _dragStartPos;
        var startR = _dragStartRot;
        var startS = _dragStartScale;
        _workspace.Undo.Push(new DelegateCommand(
            $"Move {node.Name}",
            () => { doc.SetLocalTransform(node, localPos, localRot, scale); SyncPrefab(doc, sync, world); },
            () => { doc.SetLocalTransform(node, startP, startR, startS); SyncPrefab(doc, sync, world); },
            mergeKey: _dragMergeKey));
        world.Name = doc.DisplayName + "*";

        if (dragEnded) _draggingNode = false;
    }

    private void RenderLevelTree(RenderWorld world, LevelDocument doc, LevelShadowSync sync, string filter)
    {
        if (ImGui.SmallButton("+ Node"))
        {
            var added = doc.AddNode();
            SyncLevel(doc, sync, world);
            _workspace.Selection.SelectDocumentNode(world, added.Id);
        }

        ImGui.SameLine();
        if (ImGui.SmallButton(doc.Dirty ? "Save*" : "Save"))
            SaveOrSaveAsActive();

        if (doc.FilePath is not null && _publisher.CanPublish)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("Cook & Publish"))
                CookAndPublishActive();
        }

        if (ImGui.CollapsingHeader("Environment###lvl_env"))
        {
            doc.Environment ??= new JsonObject();
            var envChanged = false;
            var sun = doc.Environment["sun"] as JsonObject ?? (JsonObject)(doc.Environment["sun"] = new JsonObject());
            var tod = sun["timeOfDay"]?.GetValue<f32>() ?? 10f;
            if (ImGui.SliderFloat("Time of Day", ref tod, 0f, 24f, "%.1f h")) { sun["timeOfDay"] = tod; envChanged = true; }
            var heading = sun["sunriseHeading"]?.GetValue<f32>() ?? 40f;
            if (ImGui.SliderFloat("Sun Heading", ref heading, 0f, 360f, "%.0f°")) { sun["sunriseHeading"] = heading; envChanged = true; }

            var sky = doc.Environment["sky"] as JsonObject ?? (JsonObject)(doc.Environment["sky"] = new JsonObject());
            var skyEn = sky["enabled"]?.GetValue<bool>() ?? true;
            if (ImGui.Checkbox("Sky Enabled", ref skyEn)) { sky["enabled"] = skyEn; envChanged = true; }
            var skyBr = sky["brightness"]?.GetValue<f32>() ?? 1f;
            if (ImGui.DragFloat("Sky Brightness", ref skyBr, 0.05f, 0f, 10f)) { sky["brightness"] = skyBr; envChanged = true; }

            var fog = doc.Environment["fog"] as JsonObject ?? (JsonObject)(doc.Environment["fog"] = new JsonObject());
            var fogEn = fog["enabled"]?.GetValue<bool>() ?? false;
            if (ImGui.Checkbox("Fog Enabled", ref fogEn)) { fog["enabled"] = fogEn; envChanged = true; }
            if (fogEn)
            {
                var dens = fog["density"]?.GetValue<f32>() ?? 0.02f;
                if (ImGui.DragFloat("Fog Density", ref dens, 0.002f, 0f, 1f)) { fog["density"] = dens; envChanged = true; }
                var col = PrefabDocument.ReadVec3(fog["color"], new Vector3(0.7f, 0.8f, 0.9f));
                if (ImGui.ColorEdit3("Fog Color", ref col)) { fog["color"] = PrefabDocument.WriteVec3(col); envChanged = true; }
            }

            if (envChanged)
            {
                doc.Dirty = true;
                world.Name = doc.DisplayName + "*";
                SyncLevel(doc, sync, world);
            }
        }

        if (ImGui.CollapsingHeader($"Assets (@aliases: {doc.Assets.Count})###lvl_assets"))
        {
            string? removeAlias = null;
            var aliasChanged = false;
            foreach (var (alias, target) in doc.Assets.ToArray())
            {
                var val = target;
                ImGui.SetNextItemWidth(MathF.Max(100, ImGui.GetContentRegionAvail().X - 95));
                if (ImGui.InputText($"@{alias}##al_{alias}", ref val, 256))
                {
                    doc.Assets[alias] = val;
                    aliasChanged = true;
                }

                ImGui.SameLine();
                if (ImGui.SmallButton($"x##rmal_{alias}")) removeAlias = alias;
            }

            if (removeAlias is not null)
            {
                doc.Assets.Remove(removeAlias);
                aliasChanged = true;
            }

            ImGui.SetNextItemWidth(70);
            ImGui.InputTextWithHint("##new_al_k", "alias", ref _newAliasKey, 64);
            ImGui.SameLine();
            ImGui.SetNextItemWidth(MathF.Max(80, ImGui.GetContentRegionAvail().X - 55));
            ImGui.InputTextWithHint("##new_al_v", "../Props/...", ref _newAliasPath, 256);
            ImGui.SameLine();
            if (ImGui.SmallButton("+##add_al") && !string.IsNullOrWhiteSpace(_newAliasKey) && !string.IsNullOrWhiteSpace(_newAliasPath))
            {
                doc.Assets[_newAliasKey.Trim()] = _newAliasPath.Trim();
                _newAliasKey = "";
                _newAliasPath = "";
                aliasChanged = true;
            }

            if (aliasChanged)
            {
                doc.Dirty = true;
                world.Name = doc.DisplayName + "*";
                SyncLevel(doc, sync, world);
            }
        }

        ImGui.Separator();
        foreach (var node in doc.Nodes.ToArray())
            DrawLevelSubtree(world, doc, sync, node, filter);
    }

    private void DrawLevelSubtree(RenderWorld world, LevelDocument doc, LevelShadowSync sync, LevelNode node, string filter)
    {
        if (!string.IsNullOrWhiteSpace(filter) &&
            !node.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
            node.Children.Count == 0)
            return;

        var flags = ImGuiTreeNodeFlags.OpenOnArrow | ImGuiTreeNodeFlags.SpanAvailWidth;
        if (node.Children.Count == 0) flags |= ImGuiTreeNodeFlags.Leaf;
        if (_workspace.Selection.Kind == SelectionKind.DocumentNode &&
            ReferenceEquals(_workspace.Selection.DocumentWorld, world) &&
            _workspace.Selection.DocumentNodeId == node.Id)
            flags |= ImGuiTreeNodeFlags.Selected;

        var open = ImGui.TreeNodeEx($"{node.Name}###lnode_{node.Id}", flags);
        if (ImGui.IsItemClicked())
            _workspace.Selection.SelectDocumentNode(world, node.Id);

        if (ImGui.BeginPopupContextItem($"lctx_{node.Id}"))
        {
            if (ImGui.MenuItem("Add Child"))
            {
                var child = doc.AddNode(node);
                SyncLevel(doc, sync, world);
                _workspace.Selection.SelectDocumentNode(world, child.Id);
            }

            if (ImGui.MenuItem("Duplicate"))
            {
                if (doc.DuplicateNode(node.Id) is { } copy)
                {
                    SyncLevel(doc, sync, world);
                    _workspace.Selection.SelectDocumentNode(world, copy.Id);
                }
            }

            if (ImGui.MenuItem("Delete"))
            {
                doc.DeleteNode(node.Id);
                SyncLevel(doc, sync, world);
                _workspace.Selection.Clear();
            }

            ImGui.EndPopup();
        }

        if (open)
        {
            foreach (var child in node.Children.ToArray())
                DrawLevelSubtree(world, doc, sync, child, filter);
            ImGui.TreePop();
        }
    }

    private void RenderLevelInspector(RenderWorld world, LevelDocument doc, LevelShadowSync sync, string nodeId)
    {
        var node = doc.FindNode(nodeId, out _);
        if (node is null)
        {
            ImGui.TextDisabled("Selected level node no longer exists.");
            return;
        }

        var name = node.Name;
        if (ImGui.InputText("Name", ref name, 128))
        {
            node.Name = name;
            doc.Dirty = true;
            world.Name = doc.DisplayName + "*";
        }

        ImGui.SeparatorText("Transform");
        var pos = node.Position;
        var rot = node.Rotation;
        var euler = ComponentInspector.ToEulerDegrees(rot);
        var scale = node.Scale;
        var changed = false;
        if (ImGui.DragFloat3("Position", ref pos, 0.05f)) changed = true;
        if (ImGui.DragFloat3("Rotation", ref euler, 0.5f))
        {
            rot = ComponentInspector.FromEulerDegrees(euler);
            changed = true;
        }

        if (ImGui.DragFloat3("Scale", ref scale, 0.05f)) changed = true;
        if (changed)
        {
            var prevP = node.Position;
            var prevR = node.Rotation;
            var prevS = node.Scale;
            var nextP = pos;
            var nextR = rot;
            var nextS = scale;
            _workspace.Undo.Push(new DelegateCommand(
                $"Transform {node.Name}",
                () => { node.Position = nextP; node.Rotation = nextR; node.Scale = nextS; doc.Dirty = true; SyncLevel(doc, sync, world); },
                () => { node.Position = prevP; node.Rotation = prevR; node.Scale = prevS; doc.Dirty = true; SyncLevel(doc, sync, world); },
                mergeKey: $"lxf_{node.Id}"));
            world.Name = doc.DisplayName + "*";
        }

        ImGui.SeparatorText("References & Channels");
        var channels = node.Channels ?? "";
        if (ImGui.InputText("Channels", ref channels, 64)) { node.Channels = string.IsNullOrWhiteSpace(channels) ? null : channels; doc.Dirty = true; }
        var mesh = node.Mesh ?? "";
        ImGui.SetNextItemWidth(MathF.Max(100, ImGui.GetContentRegionAvail().X - 110));
        var meshTyped = ImGui.InputText("Mesh", ref mesh, 256);
        var meshDropped = EditorDragDrop.TryAccept(AssetType.Mesh, out var droppedMesh);
        if (meshDropped && ModelPartPicker.IsRawModelReference(droppedMesh))
        {
            var levelsDir = Path.Combine(EditorPaths.FindResourcesRoot(), "Levels");
            Action<string>? autoMat = string.IsNullOrWhiteSpace(node.Material)
                ? matRef => node.Material = matRef
                : null;
            EditorDragDrop.PendingModelPick = new(droppedMesh, AssetType.Mesh, doc.FilePath, levelsDir, picked =>
            {
                node.Mesh = picked;
                doc.Dirty = true;
                world.Name = doc.DisplayName + "*";
                SyncLevel(doc, sync, world);
            }, autoMat);
        }
        else if (meshTyped || meshDropped)
        {
            var next = meshDropped ? droppedMesh : mesh;
            node.Mesh = string.IsNullOrWhiteSpace(next) ? null : next;
            doc.Dirty = true;
            SyncLevel(doc, sync, world);
        }

        ImGui.SameLine();
        if (ImGui.SmallButton("...##lvl_mesh")) EditorDragDrop.PendingCatalogFilter = AssetType.Mesh;

        var mat = node.Material ?? "";
        ImGui.SetNextItemWidth(MathF.Max(100, ImGui.GetContentRegionAvail().X - 110));
        var matTyped = ImGui.InputText("Material", ref mat, 256);
        var matDropped = EditorDragDrop.TryAccept(AssetType.Material, out var droppedMat);
        if (matDropped && ModelPartPicker.IsRawModelReference(droppedMat))
        {
            var levelsDir = Path.Combine(EditorPaths.FindResourcesRoot(), "Levels");
            EditorDragDrop.PendingModelPick = new(droppedMat, AssetType.Material, doc.FilePath, levelsDir, picked =>
            {
                node.Material = picked;
                doc.Dirty = true;
                world.Name = doc.DisplayName + "*";
                SyncLevel(doc, sync, world);
            });
        }
        else if (matTyped || matDropped)
        {
            var next = matDropped ? droppedMat : mat;
            node.Material = string.IsNullOrWhiteSpace(next) ? null : next;
            doc.Dirty = true;
            SyncLevel(doc, sync, world);
        }

        ImGui.SameLine();
        if (ImGui.SmallButton("...##lvl_mat")) EditorDragDrop.PendingCatalogFilter = AssetType.Material;

        var model = node.Model ?? "";
        ImGui.SetNextItemWidth(MathF.Max(100, ImGui.GetContentRegionAvail().X - 110));
        if (ImGui.InputText("Model", ref model, 256) || EditorDragDrop.TryAccept(AssetType.Mesh, out model))
        {
            node.Model = string.IsNullOrWhiteSpace(model) ? null : model;
            doc.Dirty = true;
            SyncLevel(doc, sync, world);
        }

        var prefab = node.Prefab ?? "";
        ImGui.SetNextItemWidth(MathF.Max(100, ImGui.GetContentRegionAvail().X - 110));
        if (ImGui.InputText("Prefab", ref prefab, 256) || EditorDragDrop.TryAccept(AssetType.Prefab, out prefab))
        {
            node.Prefab = string.IsNullOrWhiteSpace(prefab) ? null : prefab;
            doc.Dirty = true;
            SyncLevel(doc, sync, world);
        }

        ImGui.SameLine();
        if (ImGui.SmallButton("...##lvl_pfb")) EditorDragDrop.PendingCatalogFilter = AssetType.Prefab;

        ImGui.SeparatorText("Tags");
        string? removeTag = null;
        foreach (var tag in node.Tags)
        {
            ImGui.BulletText(tag);
            ImGui.SameLine();
            if (ImGui.SmallButton($"x##rmtag_{tag}")) removeTag = tag;
        }

        if (removeTag is not null)
        {
            node.Tags.Remove(removeTag);
            doc.Dirty = true;
        }

        var project = doc.FilePath is not null && Path.GetDirectoryName(doc.FilePath) is { } dir
            ? AssetProject.FindUpwards(dir)
            : null;
        ImGui.SetNextItemWidth(160);
        ImGui.InputTextWithHint("##new_tag", "tag name", ref _newTagInput, 64);
        ImGui.SameLine();
        var trimmedTag = _newTagInput.Trim();
        var isKnown = project is null || string.IsNullOrEmpty(trimmedTag) || project.Tags.Contains(trimmedTag);
        ImGui.BeginDisabled(string.IsNullOrEmpty(trimmedTag));
        if (isKnown)
        {
            if (ImGui.SmallButton("Add Tag"))
            {
                if (!node.Tags.Contains(trimmedTag, StringComparer.OrdinalIgnoreCase))
                    node.Tags.Add(trimmedTag);
                _newTagInput = "";
                doc.Dirty = true;
            }
        }
        else if (project is not null)
        {
            if (ImGui.SmallButton($"Register '{trimmedTag}' & Add"))
            {
                RegisterProjectTag(project, trimmedTag, "Added from editor");
                if (!node.Tags.Contains(trimmedTag, StringComparer.OrdinalIgnoreCase))
                    node.Tags.Add(trimmedTag);
                _newTagInput = "";
                doc.Dirty = true;
            }
        }

        ImGui.EndDisabled();

        ImGui.SeparatorText("Node Features");
        if (DrawLevelNodeFeatures(node))
        {
            doc.Dirty = true;
            world.Name = doc.DisplayName + "*";
            SyncLevel(doc, sync, world);
        }
    }

    private static bool DrawLevelNodeFeatures(LevelNode node)
    {
        var changed = false;
        string? toRemove = null;

        if (node.Extras.TryGetValue("physics", out var physNode) && physNode is JsonObject phys)
        {
            var open = ImGui.CollapsingHeader("Physics###lf_phys", ImGuiTreeNodeFlags.DefaultOpen);
            ImGui.SameLine(MathF.Max(120, ImGui.GetContentRegionAvail().X - 55));
            if (ImGui.SmallButton("Remove##rm_phys")) toRemove = "physics";
            if (open)
            {
                string[] kinds = ["static", "dynamic", "destructible"];
                var cur = phys["body"]?.GetValue<string>() ?? "static";
                var idx = Math.Max(0, Array.FindIndex(kinds, k => k.Equals(cur, StringComparison.OrdinalIgnoreCase)));
                if (ImGui.Combo("Body##lp_body", ref idx, kinds, kinds.Length)) { phys["body"] = kinds[idx]; changed = true; }
                var mat = phys["material"]?.GetValue<string>() ?? "stone";
                if (ImGui.InputText("Material##lp_mat", ref mat, 64)) { phys["material"] = mat; changed = true; }
            }
        }

        if (node.Extras.TryGetValue("light", out var lightNode) && lightNode is JsonObject light)
        {
            var open = ImGui.CollapsingHeader("Light###lf_light", ImGuiTreeNodeFlags.DefaultOpen);
            ImGui.SameLine(MathF.Max(120, ImGui.GetContentRegionAvail().X - 55));
            if (ImGui.SmallButton("Remove##rm_light")) toRemove = "light";
            if (open)
            {
                var col = PrefabDocument.ReadVec3(light["color"], Vector3.One);
                if (ImGui.ColorEdit3("Color##ll_col", ref col)) { light["color"] = PrefabDocument.WriteVec3(col); changed = true; }
                var intensity = light["intensity"]?.GetValue<f32>() ?? 10f;
                if (ImGui.DragFloat("Intensity##ll_int", ref intensity, 0.5f, 0, 5000)) { light["intensity"] = intensity; changed = true; }
                var radius = light["radius"]?.GetValue<f32>() ?? 8f;
                if (ImGui.DragFloat("Radius##ll_rad", ref radius, 0.25f, 0.1f, 500)) { light["radius"] = radius; changed = true; }
            }
        }

        if (node.Extras.TryGetValue("trigger", out var trigNode) && trigNode is JsonObject trig)
        {
            var open = ImGui.CollapsingHeader("Trigger / Physics Volume###lf_trig", ImGuiTreeNodeFlags.DefaultOpen);
            ImGui.SameLine(MathF.Max(120, ImGui.GetContentRegionAvail().X - 55));
            if (ImGui.SmallButton("Remove##rm_trig")) toRemove = "trigger";
            if (open)
            {
                var size = PrefabDocument.ReadVec3(trig["size"], new Vector3(4, 4, 4));
                if (ImGui.DragFloat3("Size##lt_size", ref size, 0.1f, 0.1f, 5000)) { trig["size"] = PrefabDocument.WriteVec3(size); changed = true; }
                var del = trig["delete"]?.GetValue<bool>() ?? false;
                if (ImGui.Checkbox("Delete entities##lt_del", ref del)) { trig["delete"] = del; changed = true; }
                var wind = PrefabDocument.ReadVec3(trig["wind"], Vector3.Zero);
                if (ImGui.DragFloat3("Wind##lt_wind", ref wind, 0.1f)) { trig["wind"] = PrefabDocument.WriteVec3(wind); changed = true; }
                var drag = trig["drag"]?.GetValue<f32>() ?? 0f;
                if (ImGui.DragFloat("Drag##lt_drag", ref drag, 0.05f, 0, 20)) { trig["drag"] = drag; changed = true; }
                var prio = trig["priority"]?.GetValue<i32>() ?? 0;
                if (ImGui.DragInt("Priority##lt_prio", ref prio)) { trig["priority"] = prio; changed = true; }
            }
        }

        if (node.Extras.TryGetValue("zone", out var zoneNode) && zoneNode is JsonObject zone)
        {
            var open = ImGui.CollapsingHeader("Mood Zone###lf_zone", ImGuiTreeNodeFlags.DefaultOpen);
            ImGui.SameLine(MathF.Max(120, ImGui.GetContentRegionAvail().X - 55));
            if (ImGui.SmallButton("Remove##rm_zone")) toRemove = "zone";
            if (open)
            {
                var size = PrefabDocument.ReadVec3(zone["size"], new Vector3(10, 5, 10));
                if (ImGui.DragFloat3("Size##lz_size", ref size, 0.1f, 0.1f, 5000)) { zone["size"] = PrefabDocument.WriteVec3(size); changed = true; }
                var blend = zone["blendDistance"]?.GetValue<f32>() ?? 2f;
                if (ImGui.DragFloat("Blend distance##lz_blend", ref blend, 0.1f, 0, 100)) { zone["blendDistance"] = blend; changed = true; }
                var prio = zone["priority"]?.GetValue<i32>() ?? 1;
                if (ImGui.DragInt("Priority##lz_prio", ref prio)) { zone["priority"] = prio; changed = true; }
            }
        }

        if (node.Extras.TryGetValue("probe", out var probeNode) && probeNode is JsonObject probe)
        {
            var open = ImGui.CollapsingHeader("Reflection Probe###lf_probe", ImGuiTreeNodeFlags.DefaultOpen);
            ImGui.SameLine(MathF.Max(120, ImGui.GetContentRegionAvail().X - 55));
            if (ImGui.SmallButton("Remove##rm_probe")) toRemove = "probe";
            if (open)
            {
                var sizeKey = probe.ContainsKey("size") ? "size" : "boxSize";
                var size = PrefabDocument.ReadVec3(probe["size"] ?? probe["boxSize"], new Vector3(8, 5, 8));
                if (ImGui.DragFloat3("Box size##lpr_size", ref size, 0.1f, 0.5f, 500)) { probe[sizeKey] = PrefabDocument.WriteVec3(size); changed = true; }
                var prio = probe["priority"]?.GetValue<i32>() ?? 0;
                if (ImGui.DragInt("Priority##lpr_prio", ref prio)) { probe["priority"] = prio; changed = true; }
            }
        }

        if (toRemove is not null)
        {
            node.Extras.Remove(toRemove);
            changed = true;
        }

        if (ImGui.BeginCombo("##add_level_feature", "+ Add Feature"))
        {
            if (!node.Extras.ContainsKey("physics") && ImGui.Selectable("Physics"))
            {
                node.Extras["physics"] = new JsonObject { ["body"] = "static", ["material"] = "stone" };
                changed = true;
            }

            if (!node.Extras.ContainsKey("light") && ImGui.Selectable("Point Light"))
            {
                node.Extras["light"] = new JsonObject { ["kind"] = "point", ["color"] = PrefabDocument.WriteVec3(Vector3.One), ["intensity"] = 20f, ["radius"] = 10f };
                changed = true;
            }

            if (!node.Extras.ContainsKey("trigger") && ImGui.Selectable("Trigger / Physics Volume"))
            {
                node.Extras["trigger"] = new JsonObject { ["size"] = PrefabDocument.WriteVec3(new Vector3(4, 4, 4)), ["delete"] = false, ["priority"] = 0 };
                changed = true;
            }

            if (!node.Extras.ContainsKey("zone") && ImGui.Selectable("Mood Zone (Camera / Fog)"))
            {
                node.Extras["zone"] = new JsonObject { ["size"] = PrefabDocument.WriteVec3(new Vector3(10, 5, 10)), ["blendDistance"] = 2f, ["priority"] = 1 };
                changed = true;
            }

            if (!node.Extras.ContainsKey("probe") && ImGui.Selectable("Reflection Probe"))
            {
                node.Extras["probe"] = new JsonObject { ["boxSize"] = PrefabDocument.WriteVec3(new Vector3(8, 5, 8)), ["priority"] = 0 };
                changed = true;
            }

            ImGui.EndCombo();
        }

        return changed;
    }

    private void ApplyLevelTransform(RenderWorld world, LevelDocument doc, LevelShadowSync sync, string nodeId,
        Vector3 pos, Quaternion rot, Vector3 scale, bool dragEnded)
    {
        var node = doc.FindNode(nodeId, out var parent);
        if (node is null) return;

        if (!_draggingNode)
        {
            _draggingNode = true;
            _dragMergeKey = $"lgizmo_{node.Id}_{Guid.NewGuid():N}";
            (_dragStartPos, _dragStartRot, _dragStartScale) = (node.Position, node.Rotation, node.Scale);
        }

        var localPos = pos;
        var localRot = rot;
        var localScale = scale;
        if (parent is not null && doc.ComputeWorldTransform(parent.Id) is var (pp, pr, ps))
        {
            var invPr = Quaternion.Inverse(pr);
            localPos = Vector3.Transform(pos - pp, invPr);
            localPos = new Vector3(
                MathF.Abs(ps.X) > 1e-5f ? localPos.X / ps.X : localPos.X,
                MathF.Abs(ps.Y) > 1e-5f ? localPos.Y / ps.Y : localPos.Y,
                MathF.Abs(ps.Z) > 1e-5f ? localPos.Z / ps.Z : localPos.Z);
            localRot = Quaternion.Normalize(invPr * rot);
            localScale = new Vector3(
                MathF.Abs(ps.X) > 1e-5f ? scale.X / ps.X : scale.X,
                MathF.Abs(ps.Y) > 1e-5f ? scale.Y / ps.Y : scale.Y,
                MathF.Abs(ps.Z) > 1e-5f ? scale.Z / ps.Z : scale.Z);
        }

        var startP = _dragStartPos;
        var startR = _dragStartRot;
        var startS = _dragStartScale;
        _workspace.Undo.Push(new DelegateCommand(
            $"Move {node.Name}",
            () => { node.Position = localPos; node.Rotation = localRot; node.Scale = localScale; doc.Dirty = true; SyncLevel(doc, sync, world); },
            () => { node.Position = startP; node.Rotation = startR; node.Scale = startS; doc.Dirty = true; SyncLevel(doc, sync, world); },
            mergeKey: _dragMergeKey));
        world.Name = doc.DisplayName + "*";

        if (dragEnded) _draggingNode = false;
    }

    private static void RegisterProjectTag(AssetProject project, string tag, string description)
    {
        var manifestPath = Path.Combine(project.RootDirectory, AssetProject.FileName);
        if (!File.Exists(manifestPath)) return;
        var source = File.ReadAllText(manifestPath);
        var root = JsonNode.Parse(source,
            documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })?.AsObject();
        if (root is null) return;
        var tags = root["tags"] as JsonObject ?? new JsonObject();
        tags[tag] = description;
        root["tags"] = tags;
        File.WriteAllText(manifestPath, SourceJson.Write(root, source));
    }

    private static List<string> FindResourceFiles(string pattern)
    {
        var root = EditorPaths.FindResourcesRoot();
        if (!Directory.Exists(root)) return [];
        return [.. Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories).OrderBy(p => p)];
    }
}
