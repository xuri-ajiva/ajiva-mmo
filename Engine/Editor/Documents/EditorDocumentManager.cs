using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Engine.Client.Core.Config;
using Engine.Editor.Assets;
using Engine.Editor.EditorLayers.Widgets;
using Engine.Editor.Management;
using Engine.Editor.Workspace;
using Engine.Client.Renderer;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Hexa.NET.ImGui;
using Engine.Server.Core.Assets.Cooking;

namespace Engine.Editor.Documents;

/// <summary>
/// Manages open <see cref="PrefabDocument"/> and <see cref="LevelDocument"/> tabs bound to Shadow
/// <see cref="RenderWorld"/>s, wiring the File menu, Scene Tree, Inspector, Gizmos, Save As, tag validation,
/// Viewport drag-and-drop, and Save/Cook &amp; Publish.
/// </summary>
internal sealed class EditorDocumentManager : IEditorWidget, IQuitGuard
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
    private readonly ILogger _logger;
    private readonly PlayMode _play;
    private readonly UnsavedChanges _unsaved;
    private readonly LiveGravityGunTarget _liveBodies;
    private readonly LiveEntityInspector _liveEntities;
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
    private bool _openLevelInPrefab;
    private string _liveSpawnRef = "";
    private Vector3 _liveSpawnPos;
    private string? _liveSpawnProblem;
    private string _newAliasKey = "";
    private string _newAliasPath = "";
    private readonly WindowConfig _window;
    private IReadOnlyList<string> _projects = [];
    private string _projectFolder = "";
    private string? _projectProblem;

    /// <summary>The path in the tree being drawn that is opened, to its last node; empty if none is.</summary>
    private IReadOnlyList<string> _revealed = [];

    public EditorDocumentManager(
        EditorWorkspace workspace,
        SceneTreePanel sceneTree,
        InspectorPanel inspector,
        LiveEntityInspector liveEntities,
        SourcePublisher publisher,
        ManagementClient management,
        AssetBrowserWidgets browser,
        LiveGravityGunTarget liveBodies,
        LiveEntityTools liveTools,
        IHostApplicationLifetime lifetime,
        WindowConfig window,
        ILogger<EditorDocumentManager> logger)
    {
        _logger = logger;
        _window = window;
        _play = new PlayMode(logger);
        _liveBodies = liveBodies;
        _liveEntities = liveEntities;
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
        workspace.GravityGunTargetOf = GravityGunTargetOf;
        workspace.LiveTools = liveTools;
        workspace.OnViewportAssetDropped = OnViewportAssetDropped;
        workspace.WorldClosed += OnWorldClosed;
        workspace.MayClose = MayClose;
        _unsaved = new UnsavedChanges
        {
            Save = SaveToClose, SaveMaterials = () => workspace.Materials?.SaveChanged(),
            CloseWorld = workspace.CloseShadowWorld, Quit = lifetime.StopApplication,
        };
        if (workspace.Materials is { } materials) materials.CatalogContains = browser.ContainsAsset;
    }

    /// <summary>Shows the document as it is; a world that plays stops, as its entities are elsewhere by now.</summary>
    private void SyncPrefab(PrefabDocument doc, PrefabShadowSync sync, RenderWorld world)
    {
        if (_play.Stop(world)) sync.Clear();
        sync.Sync(doc, _browser.ContainsAsset);
    }

    /// <inheritdoc cref="SyncPrefab"/>
    private void SyncLevel(LevelDocument doc, LevelShadowSync sync, RenderWorld world)
    {
        if (_play.Stop(world)) sync.Clear();
        sync.Sync(doc, _browser.ContainsAsset);
    }

    /// <summary>Shows every document again that doesn't play, for when something they contain changed.</summary>
    private void SyncAll()
    {
        foreach (var (world, (doc, sync)) in _prefabs)
            if (!_play.IsActive(world)) SyncPrefab(doc, sync, world);
        foreach (var (world, (doc, sync)) in _levels)
            if (!_play.IsActive(world)) SyncLevel(doc, sync, world);
    }

    private IGravityGunTarget? GravityGunTargetOf(RenderWorld world) => world.IsLive
        ? _workspace.GravityGun.Enabled ? _liveBodies : null
        : _play.SessionOf(world);

    private void RenderPlayButtons(RenderWorld world)
    {
        ImGui.SameLine();
        switch (_play.DrawButtons(world))
        {
            case PlayMode.Request.Start when _prefabs.ContainsKey(world):
                _play.Start(world, colliders: null);
                break;
            case PlayMode.Request.Start when _levels.TryGetValue(world, out var level):
                var collision = level.Sync.Collision;
                _play.Start(world, _workspace.Assets is { } assets ? token => assets.CollidersAsync(collision, token) : null);
                break;
            case PlayMode.Request.Stop when _prefabs.TryGetValue(world, out var prefab):
                SyncPrefab(prefab.Doc, prefab.Sync, world);
                break;
            case PlayMode.Request.Stop when _levels.TryGetValue(world, out var level):
                SyncLevel(level.Doc, level.Sync, world);
                break;
        }
    }

    private void OnWorldClosed(RenderWorld world)
    {
        _play.Stop(world);
        _prefabs.Remove(world);
        _levels.Remove(world);
    }

    /// <summary>What has changes in a world, or null if nothing has.</summary>
    private string? UnsavedIn(RenderWorld world)
    {
        if (_prefabs.TryGetValue(world, out var prefab)) return prefab.Doc.Dirty ? prefab.Doc.DisplayName : null;
        return _levels.TryGetValue(world, out var level) && level.Doc.Dirty ? level.Doc.DisplayName : null;
    }

    private bool MayClose(RenderWorld world)
    {
        if (UnsavedIn(world) is not { } name) return true;
        _unsaved.AskToClose(world, name);
        return false;
    }

    public bool HoldsQuit()
    {
        var (worlds, names) = Unsaved();
        if (names.Length == 0) return false;
        _unsaved.AskToQuit(worlds, names);
        return true;
    }

    /// <summary>The documents with changes, and what to call them and the materials that have some.</summary>
    private (RenderWorld[] Worlds, string[] Names) Unsaved()
    {
        RenderWorld[] worlds = [.. _prefabs.Keys.Concat(_levels.Keys).Where(world => UnsavedIn(world) is not null)];
        return (worlds, [.. worlds.Select(world => UnsavedIn(world)!), .. _workspace.Materials?.Changed.Select(material => material.Name) ?? []]);
    }

    /// <summary>Changes to another project, after asking about changes in this one. What is open is closed.</summary>
    /// <exception cref="InvalidDataException">There is no project in the folder, or it can't be read.</exception>
    private void OpenProject(string folder)
    {
        var project = EditorPaths.ProjectIn(folder);
        var (worlds, names) = Unsaved();
        if (names.Length == 0) Change();
        else _unsaved.AskToLeaveProject(worlds, names, Change);

        void Change()
        {
            foreach (var world in _prefabs.Keys.Concat(_levels.Keys).ToArray()) _workspace.CloseShadowWorld(world);
            _workspace.Materials?.Clear();
            _publisher.StopWatching();
            EditorPaths.Open(project, _logger);
            _window.Title = EditorPaths.WindowTitle();
        }
    }

    private void RenderProjectMenu()
    {
        if (!ImGui.BeginMenu("Open Project")) return;
        if (ImGui.IsWindowAppearing()) (_projects, _projectProblem) = (EditorPaths.FindProjects(), null);

        var current = EditorPaths.FindContentRoot();
        foreach (var folder in _projects)
        {
            var isOpen = folder.Equals(current, StringComparison.OrdinalIgnoreCase);
            if (ImGui.MenuItem(Path.GetRelativePath(Path.Combine(_projects[0], "..", ".."), folder), "", isOpen) && !isOpen)
                TryOpenProject(folder);
        }

        ImGui.Separator();
        ImGui.SetNextItemWidth(320);
        if (ImGui.InputTextWithHint("##folder", $"another folder with an {AssetProject.FileName}", ref _projectFolder, 512,
                ImGuiInputTextFlags.EnterReturnsTrue) && TryOpenProject(_projectFolder.Trim().Trim('"')))
            ImGui.CloseCurrentPopup();
        if (_projectProblem is not null) ImGui.TextColored(ProblemColor, _projectProblem);
        ImGui.EndMenu();
    }

    private bool TryOpenProject(string folder)
    {
        try
        {
            OpenProject(folder);
            _projectProblem = null;
            return true;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _projectProblem = e.Message;
            _logger.LogError("Can't open the project in {Folder}: {Reason}", folder, e.Message);
            return false;
        }
    }

    private bool SaveToClose(RenderWorld world)
    {
        if (UnsavedIn(world) is null) return true;
        if (Save(world)) return true;
        _workspace.SelectWorld(world);
        RequestSaveAs();
        return false;
    }

    /// <summary>Opens a material file in the material panel.</summary>
    public void OpenMaterial(string filePath)
    {
        if (_workspace.Materials is not { } materials) return;
        try
        {
            materials.Active = materials.Open(filePath);
            materials.PanelOpen = true;
        }
        catch (InvalidDataException e)
        {
            _logger.LogError("Can't open {Material}: {Reason}", filePath, e.Message);
        }
    }

    /// <summary>Shows what the selected node looks like in the material panel.</summary>
    private void OpenSelectedMaterial()
    {
        _workspace.Materials?.ShowSelected();
    }

    private void OpenMaterialButton(string id)
    {
        ImGui.SameLine();
        if (ImGui.SmallButton($"Open##open_{id}")) OpenSelectedMaterial();
        ImGui.SetItemTooltip("Look at the material and change it in the Material panel");
    }

    /// <summary>The file of the prefab that a level's selected node stands for, which decides what it looks like.</summary>
    public string? SelectedPrefabFile()
    {
        var world = _workspace.ActiveWorld;
        return ReferenceEquals(_workspace.Selection.DocumentWorld, world) && _workspace.Selection.DocumentNodeId is { } id &&
               _levels.TryGetValue(world, out var level) && level.Doc.FindNode(id, out _) is { } node
            ? PrefabFileOf(level.Doc, node)
            : null;
    }

    private static string? PrefabFileOf(LevelDocument doc, LevelNode node) => SourceFileOf(node.Prefab, doc.FilePath, "Levels", doc.Assets);

    /// <summary>The file a document names, or null if it names none that exists.</summary>
    private static string? SourceFileOf(string? reference, string? documentPath, string unsavedFolder, Dictionary<string, string>? aliases)
    {
        if (string.IsNullOrEmpty(reference) || AssetPreviewResolver.TryParseDirectId(reference, out _)) return null;
        var file = AssetPreviewResolver.SourceFile(reference,
            documentPath ?? Path.Combine(EditorPaths.FindContentRoot(), unsavedFolder, "unsaved.json"), aliases);
        return File.Exists(file) ? file : null;
    }

    private void DrawOpenPrefab(string? file)
    {
        if (file is null) return;
        if (ImGui.SmallButton("Open prefab##open_pfb")) OpenPrefab(file);
        ImGui.SetItemTooltip("Edit the prefab, also what it looks like, in a tab of its own");
    }

    private static void DrawProblem(string? problem)
    {
        if (problem is null) return;
        ImGui.PushStyleColor(ImGuiCol.Text, ProblemColor);
        ImGui.TextWrapped(problem);
        ImGui.PopStyleColor();
    }

    /// <summary>The materials that the selected entity or the node selected in the shown document uses, and may use another for.</summary>
    public IReadOnlyList<MaterialSlot> SelectedMaterials()
    {
        var world = _workspace.ActiveWorld;
        if (world.IsLive)
            return _workspace.Selection.Kind == SelectionKind.LiveEntity &&
                   _liveEntities.MaterialOf(_workspace.Selection.LiveEntity) is { } used ? [used] : [];
        if (!ReferenceEquals(_workspace.Selection.DocumentWorld, world) || _workspace.Selection.DocumentNodeId is not { } id) return [];
        if (_prefabs.TryGetValue(world, out var prefab) && prefab.Doc.Nodes.Find(node => node.Id == id) is { } part)
            return MaterialSlot.Of(prefab.Doc, part, () =>
            {
                prefab.Doc.Dirty = true;
                world.Name = prefab.Doc.DisplayName + "*";
                SyncPrefab(prefab.Doc, prefab.Sync, world);
            });
        if (_workspace.Assets is { } assets && _levels.TryGetValue(world, out var level) && level.Doc.FindNode(id, out _) is { } node)
            return MaterialSlot.Of(level.Doc, node, assets, _browser.ContainsAsset, () =>
            {
                level.Doc.Dirty = true;
                world.Name = level.Doc.DisplayName + "*";
                SyncLevel(level.Doc, level.Sync, world);
            });
        return [];
    }

    private void RenderToolbar(RenderWorld world)
    {
        if (PreviewOf(world) is not null)
        {
            RenderPlayButtons(world);
            if (_workspace.Materials is { } materials)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton("Material")) materials.PanelOpen = !materials.PanelOpen;
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Edit the materials of the selected node");
            }
        }

        if (!_levels.TryGetValue(world, out var level)) return;
        ImGui.SameLine();
        var zonesApply = level.Sync.ZonesApply;
        if (ImGui.Checkbox("Zones", ref zonesApply)) level.Sync.ZonesApply = zonesApply;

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
        var propsDir = Path.Combine(EditorPaths.FindContentRoot(), "Props");
        var rel = Path.GetRelativePath(propsDir, Path.GetFullPath(modelFilePath)).Replace('\\', '/');
        var baseName = Path.GetFileNameWithoutExtension(modelFilePath);
        var doc = PrefabDocument.CreateEmpty();
        doc.Nodes[0].Name = baseName;
        doc.Nodes[0].Components["Renderable"] = new JsonObject
        {
            ["Mesh"] = $"{rel}#mesh/{baseName}",
            ["Material"] = "",
        };
        doc.Dirty = true;
        AttachPrefab(doc);
    }

    public void CreateLevelFromModel(string modelFilePath)
    {
        var levelsDir = Path.Combine(EditorPaths.FindContentRoot(), "Levels");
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
        doc.Dirty = true;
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
            preview: world => sync = new LevelShadowSync(world, _workspace.Assets, _workspace.Materials));
        SyncLevel(doc, sync, shadow);
        _levels[shadow] = (doc, sync);
        if (doc.Nodes.Count > 0)
            _workspace.Selection.SelectDocumentNode(shadow, doc.Nodes[0].Id);
    }

    private void AttachPrefab(PrefabDocument doc)
    {
        PrefabShadowSync sync = null!;
        var shadow = _workspace.CreateShadowWorld(doc.DisplayName, preview: world => sync = new PrefabShadowSync(world, _workspace.Assets, _workspace.Materials));
        SyncPrefab(doc, sync, shadow);
        _prefabs[shadow] = (doc, sync);
        if (doc.Nodes.Count > 0)
            _workspace.Selection.SelectDocumentNode(shadow, doc.Nodes[0].Id);
    }

    public void RenderMenu()
    {
        if (!ImGui.BeginMenu("File")) return;

        RenderProjectMenu();
        ImGui.Separator();
        if (ImGui.MenuItem("New Prefab"))
            NewPrefab();

        if (ImGui.MenuItem("New Level"))
            NewLevel();

        if (ImGui.BeginMenu("Open Prefab"))
        {
            var roots = FindResourceFiles("*.prefab.json");
            if (roots.Count == 0)
                ImGui.TextDisabled("No *.prefab.json found in the project");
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
                ImGui.TextDisabled("No *.level.json found in the project");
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
            foreach (var (_, sync) in _prefabs.Values) sync.ForgetPrefabs();
            foreach (var (_, sync) in _levels.Values) sync.ForgetPrefabs();
            _previewVersion = null;
        }

        // Models and prefabs arrive in the background, and documents show what is there.
        var version = _workspace.Assets?.Version ?? 0;
        if (_previewVersion != version)
        {
            _previewVersion = version;
            SyncAll();
        }

        _workspace.Materials?.Update();

        var io = ImGui.GetIO();
        _play.Update(_workspace.ActiveWorld, io.DeltaTime);
        if (io.KeyCtrl && !io.WantTextInput && ImGui.IsKeyPressed(ImGuiKey.S))
            SaveOrSaveAsActive();

        DrawSaveAsModal();
        DrawLiveSpawnModal();
        DrawLevelInPrefabPopup();
        _unsaved.Render();
        _modelPicker.Render(_browser.ContainsAsset);
    }

    private void SaveOrSaveAsActive()
    {
        _workspace.Materials?.SaveChanged();
        if (PreviewOf(_workspace.ActiveWorld) is not null && !Save(_workspace.ActiveWorld)) RequestSaveAs();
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

        if (!ImGui.BeginPopupModal("Save Document As", ImGuiWindowFlags.AlwaysAutoResize))
            return;

        var isPrefab = _prefabs.ContainsKey(_workspace.ActiveWorld);
        var folder = Path.Combine(EditorPaths.FindContentRoot(), isPrefab ? "Props" : "Levels");
        var ext = isPrefab ? ".prefab.json" : ".level.json";

        ImGui.Text($"Folder: {folder}");
        ImGui.InputText("Name", ref _saveAsName, 128);
        ImGui.TextDisabled($"File: {_saveAsName.Trim()}{ext}");
        ImGui.Separator();

        ImGui.BeginDisabled(string.IsNullOrWhiteSpace(_saveAsName));
        if (ImGui.Button("Save"))
        {
            _workspace.Materials?.SaveChanged();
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
            _unsaved.Continue();
        }

        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
        {
            _unsaved.Cancel();
            ImGui.CloseCurrentPopup();
        }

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
            var id = AssetPreviewResolver.TryParseDirectId(_liveSpawnRef, out var directId)
                ? directId
                : AssetId.FromKey($"{AssetPreviewResolver.DefaultKey(_liveSpawnRef)}/prefab");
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
            if (type == AssetType.Level)
            {
                _openLevelInPrefab = true;
                return;
            }

            if (type == AssetType.Prefab)
            {
                var part = p.Doc.AddNode(-1, DroppedAsset.NameOf(reference, _browser.NameOf));
                part.Prefab = DroppedAsset.ReferenceFrom(p.Doc.FilePath, "Props", DroppedAsset.FileOf(reference, type, _browser.NameOf));
                p.Doc.SetLocalTransform(part, worldPos, Quaternion.Identity, Vector3.One);
                SyncPrefab(p.Doc, p.Sync, world);
                _workspace.Selection.SelectDocumentNode(world, part.Id);
                world.Name = p.Doc.DisplayName + "*";
                return;
            }

            string? pickedAutoMat = null;
            void PlacePrefabMesh(string meshRef)
            {
                var node = p.Doc.AddNode(-1, DroppedAsset.NameOf(reference, _browser.NameOf));
                p.Doc.SetLocalTransform(node, worldPos, Quaternion.Identity, Vector3.One);
                node.Components["Renderable"] = new JsonObject { ["Mesh"] = meshRef, ["Material"] = pickedAutoMat ?? "" };
                SyncPrefab(p.Doc, p.Sync, world);
                _workspace.Selection.SelectDocumentNode(world, node.Id);
                world.Name = p.Doc.DisplayName + "*";
            }

            if (type == AssetType.Mesh && ModelPartPicker.IsRawModelReference(reference))
            {
                var propsDir = Path.Combine(EditorPaths.FindContentRoot(), "Props");
                EditorDragDrop.PendingModelPick = new(reference, AssetType.Mesh, p.Doc.FilePath, propsDir,
                    PlacePrefabMesh, matRef => pickedAutoMat = matRef);
            }
            else
                PlacePrefabMesh(DroppedAsset.ReferenceFrom(p.Doc.FilePath, "Props", DroppedAsset.FileOf(reference, type, _browser.NameOf)));
        }
        else if (_levels.TryGetValue(world, out var l))
        {
            string? pickedAutoMat = null;
            void PlaceLevelNode(string assetRef)
            {
                var node = l.Doc.AddNode(null, DroppedAsset.NameOf(reference, _browser.NameOf));
                var assets = AssetsOf(l.Doc, () => { });
                assetRef = assets.Listed(assetRef);
                node.Position = worldPos;
                if (type == AssetType.Prefab) node.Prefab = assetRef;
                else if (type == AssetType.Level) node.Extras[LevelNode.SubLevelKey] = SubLevel(assetRef, l.Doc);
                else
                {
                    node.Mesh = assetRef;
                    if (!string.IsNullOrEmpty(pickedAutoMat)) node.Material = assets.Listed(pickedAutoMat);
                }

                SyncLevel(l.Doc, l.Sync, world);
                _workspace.Selection.SelectDocumentNode(world, node.Id);
                world.Name = l.Doc.DisplayName + "*";
            }

            if (type == AssetType.Mesh && ModelPartPicker.IsRawModelReference(reference))
            {
                var levelsDir = Path.Combine(EditorPaths.FindContentRoot(), "Levels");
                EditorDragDrop.PendingModelPick = new(reference, AssetType.Mesh, l.Doc.FilePath, levelsDir,
                    PlaceLevelNode, matRef => pickedAutoMat = matRef);
            }
            else
                PlaceLevelNode(DroppedAsset.ReferenceFrom(l.Doc.FilePath, "Levels", DroppedAsset.FileOf(reference, type, _browser.NameOf)));
        }
    }

    /// <summary>A level put into another: always there if its file is a part of this project, and streamed otherwise.</summary>
    private static JsonObject SubLevel(string reference, LevelDocument into)
    {
        var level = new JsonObject { ["level"] = reference };
        if (SourceFileOf(reference, into.FilePath, "Levels", into.Assets) is not null) level["embedded"] = true;
        return level;
    }

    private void DrawLevelInPrefabPopup()
    {
        if (_openLevelInPrefab) ImGui.OpenPopup("Level in a prefab");
        _openLevelInPrefab = false;
        if (!ImGui.BeginPopup("Level in a prefab")) return;
        ImGui.Text("A prefab can't contain a level. Put both into a level instead.");
        ImGui.EndPopup();
    }

    /// <summary>Writes the document of a world to its file; false if it has none yet.</summary>
    private bool Save(RenderWorld world)
    {
        if (_prefabs.TryGetValue(world, out var prefab) && prefab.Doc.FilePath is not null)
        {
            prefab.Doc.Save();
            world.Name = prefab.Doc.DisplayName;
            SyncAll();
            return true;
        }

        if (!_levels.TryGetValue(world, out var level) || level.Doc.FilePath is null) return false;
        level.Doc.Save();
        world.Name = level.Doc.DisplayName;
        SyncAll();
        return true;
    }

    private void CookAndPublishActive()
    {
        _workspace.Materials?.SaveChanged();
        if (_prefabs.TryGetValue(_workspace.ActiveWorld, out var active) && active.Doc.FilePath is not null)
        {
            active.Doc.Save();
            _workspace.ActiveWorld.Name = active.Doc.DisplayName;
            _publisher.Publish(new SourceCookInput(active.Doc.FilePath));
        }
        else if (_levels.TryGetValue(_workspace.ActiveWorld, out var lvl) && lvl.Doc.FilePath is not null)
        {
            lvl.Doc.Save();
            _workspace.ActiveWorld.Name = lvl.Doc.DisplayName;
            _publisher.Publish(new SourceCookInput(lvl.Doc.FilePath));
        }
    }

    private void OpenToRevealed(string nodeId)
    {
        if (_revealed.Count > 0 && _revealed[^1] != nodeId && _revealed.Contains(nodeId)) ImGui.SetNextItemOpen(true);
    }

    private void ScrollToRevealed(string nodeId)
    {
        if (_revealed.Count > 0 && _revealed[^1] == nodeId) SceneTreePanel.ScrollToItem();
    }

    private void RenderShadowTree(RenderWorld world, string filter, string? reveal)
    {
        _revealed = reveal is null ? []
            : _levels.TryGetValue(world, out var level) ? level.Doc.PathTo(reveal)
            : _prefabs.TryGetValue(world, out var prefab) ? prefab.Doc.PathTo(reveal) : [];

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

        OpenToRevealed(node.Id);
        var open = ImGui.TreeNodeEx($"{TreeIcons.Room}{node.Name}###pnode_{node.Id}", flags);
        ScrollToRevealed(node.Id);
        TreeIcons.OnTreeNode(TreeIcons.Of(node, children.Count > 0));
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
        DrawProblem(sync.ProblemOf(nodeId));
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

        var assets = new AssetFields(doc.FilePath, "Props", _browser, Changed) { OpenMaterial = OpenSelectedMaterial };
        var contained = node.Prefab ?? "";
        if (AssetField.Draw("Prefab", ref contained, AssetType.Prefab, null, assets, picked => node.Prefab = picked))
        {
            node.Prefab = NullIfEmpty(contained);
            Changed();
        }

        DrawOpenPrefab(SourceFileOf(node.Prefab, doc.FilePath, "Props", null));
        ImGui.SeparatorText(string.IsNullOrEmpty(node.Prefab) ? "Components" : "Components instead of the prefab's");
        if (ComponentInspector.Draw(node.Components, assets)) Changed();

        void Changed()
        {
            doc.Dirty = true;
            world.Name = doc.DisplayName + "*";
            SyncPrefab(doc, sync, world);
        }
    }

    private (Vector3 Position, Quaternion Rotation, Vector3 Scale)? TryGetDocumentTransform(RenderWorld world, string nodeId)
    {
        if (_play.IsActive(world)) return null;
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
            var environment = doc.Environment ?? [];
            if (sync.LevelProblem is { } levelProblem) ImGui.TextColored(ProblemColor, levelProblem);
            var envChanged = EnvironmentInspector.Draw(environment);
            if (envChanged)
            {
                doc.Environment = environment;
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
                var aliasTyped = ImGui.InputText($"@{alias}##al_{alias}", ref val, 256);
                if (AcceptAliasTarget(doc, ref val) || aliasTyped)
                {
                    doc.Assets[alias] = val;
                    aliasChanged = true;
                }

                if (AssetPreviewResolver.TryParseDirectId(val, out var listed)) ImGui.SetItemTooltip(_browser.NameOf(listed) ?? "Not in the catalog");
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
            ImGui.InputTextWithHint("##new_al_v", "../Props/... or drop a file", ref _newAliasPath, 256);
            if (AcceptAliasTarget(doc, ref _newAliasPath) && string.IsNullOrWhiteSpace(_newAliasKey))
                _newAliasKey = DroppedAsset.NameOf(_newAliasPath, _browser.NameOf);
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

    /// <summary>Takes what is dropped on the field drawn last, a project file or an asset of the catalog, as the level would name it.</summary>
    private bool AcceptAliasTarget(LevelDocument doc, ref string target)
    {
        foreach (var type in (ReadOnlySpan<AssetType>)[AssetType.Mesh, AssetType.Prefab, AssetType.Level, AssetType.Material, AssetType.Texture])
        {
            if (!EditorDragDrop.TryAccept(type, out var dropped)) continue;
            target = DroppedAsset.ReferenceFrom(doc.FilePath, "Levels", DroppedAsset.FileOf(dropped, type, _browser.NameOf));
            return true;
        }

        return false;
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

        OpenToRevealed(node.Id);
        var open = ImGui.TreeNodeEx($"{TreeIcons.Room}{node.Name}###lnode_{node.Id}", flags);
        ScrollToRevealed(node.Id);
        TreeIcons.OnTreeNode(TreeIcons.Of(node));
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

        DrawProblem(sync.ProblemOf(nodeId));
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
        var assets = AssetsOf(doc, Changed);
        var drawn = !string.IsNullOrWhiteSpace(node.Mesh);
        var mesh = node.Mesh ?? "";
        if (AssetField.Draw("Mesh", ref mesh, AssetType.Mesh, null, assets, picked => node.Mesh = picked,
                string.IsNullOrWhiteSpace(node.Material) ? material => node.Material = material : null))
        {
            node.Mesh = NullIfEmpty(mesh);
            Changed();
        }

        var mat = node.Material ?? "";
        if (AssetField.Draw("Material", ref mat, AssetType.Material, drawn ? "A mesh needs a material to be drawn." : null, assets,
                picked => node.Material = picked))
        {
            node.Material = NullIfEmpty(mat);
            Changed();
        }

        var model = node.Model ?? "";
        ImGui.SetNextItemWidth(MathF.Max(100, ImGui.GetContentRegionAvail().X - 150));
        var modelTyped = ImGui.InputText("Model", ref model, 256);
        if (EditorDragDrop.TryAccept(AssetType.Mesh, out var droppedModel))
        {
            model = assets.Dropped(droppedModel, AssetType.Level);
            modelTyped = true;
        }

        if (modelTyped)
        {
            node.Model = NullIfEmpty(model);
            Changed();
        }

        if (!string.IsNullOrEmpty(node.Model)) OpenMaterialButton("model");

        var prefab = node.Prefab ?? "";
        if (AssetField.Draw("Prefab", ref prefab, AssetType.Prefab, null, assets, picked => node.Prefab = picked))
        {
            node.Prefab = NullIfEmpty(prefab);
            Changed();
        }

        DrawOpenPrefab(PrefabFileOf(doc, node));

        if (drawn || !string.IsNullOrEmpty(node.Model) || !string.IsNullOrEmpty(node.Prefab))
        {
            var castShadows = node.CastShadows;
            if (ImGui.Checkbox("Casts shadows", ref castShadows))
            {
                node.CastShadows = castShadows;
                Changed();
            }

            ImGui.SetItemTooltip("Turn it off for what has a lamp inside, so the light gets out.\nA prefab decides for each of its meshes unless it is off here.");
        }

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
        if (LevelNodeInspector.Draw(doc, node, sync.MeshesOf(node, doc, _browser.ContainsAsset), assets)) Changed();

        void Changed()
        {
            doc.Dirty = true;
            world.Name = doc.DisplayName + "*";
            SyncLevel(doc, sync, world);
        }
    }

    private AssetFields AssetsOf(LevelDocument doc, Action changed) =>
        new(doc.FilePath, "Levels", _browser, changed) 
        {
            Level = doc, OpenMaterial = OpenSelectedMaterial,
            OpenLevel = node =>
            {
                if (SourceFileOf(node.SubLevelReference, doc.FilePath, "Levels", doc.Assets) is { } file) OpenLevel(file);
            },
        };

    private static string? NullIfEmpty(string text) => string.IsNullOrWhiteSpace(text) ? null : text;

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
        var root = EditorPaths.FindContentRoot();
        if (!Directory.Exists(root)) return [];
        return [.. Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories).OrderBy(p => p)];
    }
}
