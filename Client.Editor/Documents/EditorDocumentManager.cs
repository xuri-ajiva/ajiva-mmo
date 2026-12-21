using System.Numerics;
using Client.Editor.Assets;
using Client.Editor.EditorLayers.Widgets;
using Client.Editor.Workspace;
using Client.Renderer;
using Hexa.NET.ImGui;

namespace Client.Editor.Documents;

/// <summary>
/// Manages open <see cref="PrefabDocument"/> (and later <c>LevelDocument</c>) tabs bound to Shadow
/// <see cref="RenderWorld"/>s, wiring the File menu, Scene Tree, Inspector, Gizmos, and Save/Cook &amp; Publish.
/// </summary>
internal sealed class EditorDocumentManager : IEditorWidget
{
    private readonly EditorWorkspace _workspace;
    private readonly SourcePublisher _publisher;
    private readonly Dictionary<RenderWorld, (PrefabDocument Doc, PrefabShadowSync Sync)> _prefabs = [];
    private string _dragMergeKey = "";
    private Vector3 _dragStartPos;
    private Quaternion _dragStartRot;
    private Vector3 _dragStartScale;
    private bool _draggingNode;

    public EditorDocumentManager(
        EditorWorkspace workspace,
        SceneTreePanel sceneTree,
        InspectorPanel inspector,
        SourcePublisher publisher)
    {
        _workspace = workspace;
        _publisher = publisher;

        sceneTree.RenderShadowTree = RenderShadowTree;
        inspector.RenderDocumentInspector = RenderDocumentInspector;
        workspace.TryGetDocumentTransform = TryGetDocumentTransform;
        workspace.ApplyDocumentTransform = ApplyDocumentTransform;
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

    private void AttachPrefab(PrefabDocument doc)
    {
        var shadow = _workspace.CreateShadowWorld(doc.DisplayName, loadStudioFloor: true);
        var sync = new PrefabShadowSync();
        sync.Sync(doc, shadow);
        _prefabs[shadow] = (doc, sync);
        if (doc.Nodes.Count > 0)
            _workspace.Selection.SelectDocumentNode(shadow, doc.Nodes[0].Id);
    }

    public void RenderMenu()
    {
        if (!ImGui.BeginMenu("File")) return;

        if (ImGui.MenuItem("New Prefab"))
            NewPrefab();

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

        var hasDoc = _prefabs.TryGetValue(_workspace.ActiveWorld, out var active);
        ImGui.Separator();
        if (ImGui.MenuItem("Save", "Ctrl+S", false, hasDoc && active.Doc.FilePath is not null))
            SaveActive();

        if (ImGui.MenuItem("Cook & Publish", string.Empty, false, hasDoc && active.Doc.FilePath is not null && _publisher.CanPublish))
            CookAndPublishActive();

        ImGui.EndMenu();
    }

    public void Render()
    {
        var io = ImGui.GetIO();
        if (io.KeyCtrl && !io.WantTextInput && ImGui.IsKeyPressed(ImGuiKey.S))
            SaveActive();
    }

    private void SaveActive()
    {
        if (!_prefabs.TryGetValue(_workspace.ActiveWorld, out var active) || active.Doc.FilePath is null) return;
        active.Doc.Save();
        _workspace.ActiveWorld.Name = active.Doc.DisplayName;
    }

    private void CookAndPublishActive()
    {
        if (!_prefabs.TryGetValue(_workspace.ActiveWorld, out var active) || active.Doc.FilePath is null) return;
        active.Doc.Save();
        _workspace.ActiveWorld.Name = active.Doc.DisplayName;
        var key = Path.GetFileName(active.Doc.FilePath).Replace(".prefab.json", "", StringComparison.OrdinalIgnoreCase);
        _publisher.Publish(new SourceCookInput(active.Doc.FilePath, Path.GetDirectoryName(active.Doc.FilePath), key, 1f, 1));
    }

    private void RenderShadowTree(RenderWorld world, string filter)
    {
        if (!_prefabs.TryGetValue(world, out var entry)) return;
        var (doc, sync) = entry;

        if (ImGui.SmallButton("+ Root"))
        {
            var added = doc.AddNode(-1);
            sync.Sync(doc, world);
            _workspace.Selection.SelectDocumentNode(world, added.Id);
        }

        ImGui.SameLine();
        if (doc.FilePath is not null && ImGui.SmallButton(doc.Dirty ? "Save*" : "Save"))
            SaveActive();

        if (doc.FilePath is not null && _publisher.CanPublish)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("Cook & Publish"))
                CookAndPublishActive();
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

        if (ImGui.BeginPopupContextItem($"ctx_{node.Id}"))
        {
            if (ImGui.MenuItem("Add Child"))
            {
                var child = doc.AddNode(index);
                sync.Sync(doc, world);
                _workspace.Selection.SelectDocumentNode(world, child.Id);
            }

            if (ImGui.MenuItem("Duplicate"))
            {
                if (doc.DuplicateNode(index) is { } copy)
                {
                    sync.Sync(doc, world);
                    _workspace.Selection.SelectDocumentNode(world, copy.Id);
                }
            }

            if (ImGui.MenuItem("Delete"))
            {
                doc.DeleteNode(index);
                sync.Sync(doc, world);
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
                () => { doc.SetLocalTransform(node, nextPos, nextRot, nextScale); sync.Sync(doc, world); },
                () => { doc.SetLocalTransform(node, prev.Position, prev.Rotation, prev.Scale); sync.Sync(doc, world); },
                mergeKey: $"xf_{node.Id}"));
            world.Name = doc.DisplayName + (doc.Dirty ? "*" : "");
        }

        ImGui.SeparatorText("Components");
        if (ComponentInspector.Draw(node))
        {
            doc.Dirty = true;
            world.Name = doc.DisplayName + "*";
            sync.Sync(doc, world);
        }
    }

    private (Vector3 Position, Quaternion Rotation, Vector3 Scale)? TryGetDocumentTransform(RenderWorld world, string nodeId)
    {
        if (!_prefabs.TryGetValue(world, out var entry)) return null;
        var idx = entry.Doc.IndexOf(nodeId);
        return idx < 0 ? null : entry.Doc.ComputeWorldTransform(idx);
    }

    private void ApplyDocumentTransform(RenderWorld world, string nodeId, Vector3 pos, Quaternion rot, Vector3 scale, bool dragEnded)
    {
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

        // Convert world transform back to local when parented.
        var localPos = pos;
        var localRot = rot;
        var localScale = scale;
        if (node.Parent >= 0 && node.Parent < doc.Nodes.Count)
        {
            var (pp, pr, ps) = doc.ComputeWorldTransform(node.Parent);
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
            () => { doc.SetLocalTransform(node, localPos, localRot, localScale); sync.Sync(doc, world); },
            () => { doc.SetLocalTransform(node, startP, startR, startS); sync.Sync(doc, world); },
            mergeKey: _dragMergeKey));
        world.Name = doc.DisplayName + "*";

        if (dragEnded) _draggingNode = false;
    }

    private static List<string> FindResourceFiles(string pattern)
    {
        var root = Path.Combine(Directory.GetCurrentDirectory(), "Client", "resources");
        if (!Directory.Exists(root)) return [];
        return [.. Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories).OrderBy(p => p)];
    }
}
