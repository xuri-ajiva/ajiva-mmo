using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Client.Editor.Assets;
using Client.Editor.EditorLayers.Widgets;
using Client.Editor.Workspace;
using Client.Renderer;
using Common.Ecs;
using Hexa.NET.ImGui;
using Server.Common.Assets.Cooking;

namespace Client.Editor.Documents;

/// <summary>
/// Manages open <see cref="PrefabDocument"/> and <see cref="LevelDocument"/> tabs bound to Shadow
/// <see cref="RenderWorld"/>s, wiring the File menu, Scene Tree, Inspector, Gizmos, tag validation, and Save/Cook &amp; Publish.
/// </summary>
internal sealed class EditorDocumentManager : IEditorWidget
{
    private readonly EditorWorkspace _workspace;
    private readonly SourcePublisher _publisher;
    private readonly Dictionary<RenderWorld, (PrefabDocument Doc, PrefabShadowSync Sync)> _prefabs = [];
    private readonly Dictionary<RenderWorld, (LevelDocument Doc, LevelShadowSync Sync)> _levels = [];
    private string _dragMergeKey = "";
    private Vector3 _dragStartPos;
    private Quaternion _dragStartRot;
    private Vector3 _dragStartScale;
    private bool _draggingNode;
    private string _newTagInput = "";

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
        workspace.TryPickDocumentNode = TryPickDocumentNode;
    }

    private string? TryPickDocumentNode(RenderWorld world, EntityId entity)
    {
        if (_prefabs.TryGetValue(world, out var p)) return p.Sync.TryGetNodeId(entity);
        if (_levels.TryGetValue(world, out var l)) return l.Sync.TryGetNodeId(entity);
        return null;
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
        var sync = new LevelShadowSync();
        var shadow = _workspace.CreateShadowWorld(doc.DisplayName, showStudioGrid: true, debugLineSources: [sync]);
        sync.Sync(doc, shadow);
        _levels[shadow] = (doc, sync);
        if (doc.Nodes.Count > 0)
            _workspace.Selection.SelectDocumentNode(shadow, doc.Nodes[0].Id);
    }

    private void AttachPrefab(PrefabDocument doc)
    {
        var sync = new PrefabShadowSync();
        var shadow = _workspace.CreateShadowWorld(doc.DisplayName, showStudioGrid: true, debugLineSources: [sync]);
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

        var hasPath = (_prefabs.TryGetValue(_workspace.ActiveWorld, out var activePrefab) && activePrefab.Doc.FilePath is not null)
                      || (_levels.TryGetValue(_workspace.ActiveWorld, out var activeLevel) && activeLevel.Doc.FilePath is not null);
        ImGui.Separator();
        if (ImGui.MenuItem("Save", "Ctrl+S", false, hasPath))
            SaveActive();

        if (ImGui.MenuItem("Cook & Publish", string.Empty, false, hasPath && _publisher.CanPublish))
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

    private void RenderLevelTree(RenderWorld world, LevelDocument doc, LevelShadowSync sync, string filter)
    {
        if (ImGui.SmallButton("+ Node"))
        {
            var added = doc.AddNode();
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
                sync.Sync(doc, world);
                _workspace.Selection.SelectDocumentNode(world, child.Id);
            }

            if (ImGui.MenuItem("Duplicate"))
            {
                if (doc.DuplicateNode(node.Id) is { } copy)
                {
                    sync.Sync(doc, world);
                    _workspace.Selection.SelectDocumentNode(world, copy.Id);
                }
            }

            if (ImGui.MenuItem("Delete"))
            {
                doc.DeleteNode(node.Id);
                sync.Sync(doc, world);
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
                () => { node.Position = nextP; node.Rotation = nextR; node.Scale = nextS; doc.Dirty = true; sync.Sync(doc, world); },
                () => { node.Position = prevP; node.Rotation = prevR; node.Scale = prevS; doc.Dirty = true; sync.Sync(doc, world); },
                mergeKey: $"lxf_{node.Id}"));
            world.Name = doc.DisplayName + "*";
        }

        ImGui.SeparatorText("References & Channels");
        var channels = node.Channels ?? "";
        if (ImGui.InputText("Channels", ref channels, 64)) { node.Channels = string.IsNullOrWhiteSpace(channels) ? null : channels; doc.Dirty = true; }
        var mesh = node.Mesh ?? "";
        if (ImGui.InputText("Mesh", ref mesh, 256) || SourceBrowserView.TryAcceptDrop(out mesh))
        {
            node.Mesh = string.IsNullOrWhiteSpace(mesh) ? null : mesh;
            doc.Dirty = true;
            sync.Sync(doc, world);
        }

        var mat = node.Material ?? "";
        if (ImGui.InputText("Material", ref mat, 256) || SourceBrowserView.TryAcceptDrop(out mat))
        {
            node.Material = string.IsNullOrWhiteSpace(mat) ? null : mat;
            doc.Dirty = true;
        }

        var model = node.Model ?? "";
        if (ImGui.InputText("Model", ref model, 256) || SourceBrowserView.TryAcceptDrop(out model))
        {
            node.Model = string.IsNullOrWhiteSpace(model) ? null : model;
            doc.Dirty = true;
            sync.Sync(doc, world);
        }

        var prefab = node.Prefab ?? "";
        if (ImGui.InputText("Prefab", ref prefab, 256) || SourceBrowserView.TryAcceptDrop(out prefab))
        {
            node.Prefab = string.IsNullOrWhiteSpace(prefab) ? null : prefab;
            doc.Dirty = true;
            sync.Sync(doc, world);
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
        if (DrawLevelNodeFeatures(node))
        {
            doc.Dirty = true;
            world.Name = doc.DisplayName + "*";
            sync.Sync(doc, world);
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
                var size = PrefabDocument.ReadVec3(probe["boxSize"], new Vector3(8, 5, 8));
                if (ImGui.DragFloat3("Box size##lpr_size", ref size, 0.1f, 0.5f, 500)) { probe["boxSize"] = PrefabDocument.WriteVec3(size); changed = true; }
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
            () => { node.Position = localPos; node.Rotation = localRot; node.Scale = localScale; doc.Dirty = true; sync.Sync(doc, world); },
            () => { node.Position = startP; node.Rotation = startR; node.Scale = startS; doc.Dirty = true; sync.Sync(doc, world); },
            mergeKey: _dragMergeKey));
        world.Name = doc.DisplayName + "*";

        if (dragEnded) _draggingNode = false;
    }

    private static void RegisterProjectTag(AssetProject project, string tag, string description)
    {
        var manifestPath = Path.Combine(project.RootDirectory, AssetProject.FileName);
        if (!File.Exists(manifestPath)) return;
        var root = JsonNode.Parse(File.ReadAllText(manifestPath),
            documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })?.AsObject();
        if (root is null) return;
        var tags = root["tags"] as JsonObject ?? new JsonObject();
        tags[tag] = description;
        root["tags"] = tags;
        File.WriteAllText(manifestPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    private static List<string> FindResourceFiles(string pattern)
    {
        var root = EditorPaths.FindResourcesRoot();
        if (!Directory.Exists(root)) return [];
        return [.. Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories).OrderBy(p => p)];
    }
}
