using Engine.Client.Renderer.ClientCommon;
using System.Numerics;
using Engine.Editor.Workspace;
using Engine.Client.Renderer;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.SpacialPartitioning;
using Hexa.NET.ImGui;

namespace Engine.Editor.EditorLayers.Widgets;

/// <summary>
/// Unified Scene Tree (Hierarchy) panel. In the Live World it shows static level items and a virtualized, filterable
/// Dynamic Entities list (grouped by chunk or flat); in Shadow Worlds it shows the editable document hierarchy.
/// </summary>
public sealed class SceneTreePanel(EditorWorkspace workspace) : IEditorWidget
{
    private static readonly HashSet<Type> EverywhereTypes = [typeof(NetState), typeof(Position), typeof(Rotation), typeof(Scale),
        typeof(Renderable), typeof(Velocity), typeof(PhysicsBody)];

    private bool _windowOpen = true;
    private string _filter = "";
    private bool _groupByChunk = true;
    private bool _followSelection = true;
    private (EntityId Entity, RenderWorld? World, string? Node) _shownSelection;

    private readonly List<EntityId> _flatEntities = [];
    private readonly Dictionary<ChunkCoord, List<EntityId>> _byChunk = [];
    private readonly List<ChunkCoord> _chunkOrder = [];

    /// <summary>
    /// Optional hook for E3/E4 document editors to draw the editable node tree of a Shadow World: the world, the filter,
    /// and the id of a node to open the tree to and scroll to, if any.
    /// </summary>
    public Action<RenderWorld, string, string?>? RenderShadowTree { get; set; }

    public ref bool WindowOpen => ref _windowOpen;

    public void RenderMenu()
    {
        if (ImGui.BeginMenu("View"))
        {
            ImGui.MenuItem("Scene Tree", string.Empty, ref _windowOpen);
            ImGui.EndMenu();
        }
    }

    public void Render()
    {
        if (!_windowOpen) return;

        if (ImGui.Begin("Scene Tree", ref _windowOpen))
        {
            var world = workspace.ActiveWorld;
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##tree_filter", "Filter...", ref _filter, 128);

            ImGui.Checkbox("Follow selection", ref _followSelection);
            ImGui.SetItemTooltip("Opens the tree to what you select elsewhere, such as in the viewport.");

            var here = IsSelectionIn(world);
            var reveal = _followSelection && here && Selected() != _shownSelection;
            if (here) _shownSelection = Selected();
            if (world.IsLive)
                RenderLiveTree(world, reveal ? workspace.Selection.LiveEntity : EntityId.Invalid);
            else if (RenderShadowTree is not null)
                RenderShadowTree(world, _filter, reveal ? workspace.Selection.DocumentNodeId : null);
            else
                RenderGenericShadowEntities(world);
        }

        ImGui.End();
    }

    private bool IsSelectionIn(RenderWorld world) => workspace.Selection.Kind switch
    {
        SelectionKind.LiveEntity => world.IsLive,
        SelectionKind.DocumentNode => ReferenceEquals(workspace.Selection.DocumentWorld, world),
        _ => false,
    };

    private (EntityId, RenderWorld?, string?) Selected() =>
        (workspace.Selection.LiveEntity, workspace.Selection.DocumentWorld, workspace.Selection.DocumentNodeId);

    /// <summary>Scrolls to the item drawn last unless it is in view.</summary>
    public static void ScrollToItem()
    {
        if (!ImGui.IsItemVisible()) ImGui.SetScrollHereY();
    }

    /// <param name="reveal">Opens the tree to this entity and scrolls to it, if it is there.</param>
    private void RenderLiveTree(RenderWorld active, EntityId reveal)
    {
        var levelData = active.Scene.CurrentLevelData;
        var levelStatus = active.Scene.AssetLevel;
        var levelLabel = levelStatus is not null
            ? $"{TreeIcons.Room}Level: {levelStatus.Level} (rev {levelStatus.Revision})###live_level"
            : $"{TreeIcons.Room}Level (none)###live_level";

        var levelOpen = ImGui.TreeNodeEx(levelLabel, ImGuiTreeNodeFlags.DefaultOpen);
        TreeIcons.OnTreeNode(TreeIcon.Level);
        if (levelOpen)
        {
            if (levelData is not null)
            {
                ImGui.BulletText($"Static meshes: {active.Scene.RenderableInstances.Meshes.Count}");
                if (levelData.Lights.Count > 0 && OpenGroup(TreeIcon.Light, $"Lights ({levelData.Lights.Count})###lvl_lights"))
                {
                    for (var i = 0; i < levelData.Lights.Count; i++)
                        ImGui.BulletText($"{levelData.Lights[i].Kind} #{i} @ {levelData.Lights[i].Position:F1}");
                    ImGui.TreePop();
                }

                if (levelData.Probes.Count > 0 && OpenGroup(TreeIcon.Probe, $"Probes ({levelData.Probes.Count})###lvl_probes"))
                {
                    for (var i = 0; i < levelData.Probes.Count; i++)
                        ImGui.BulletText($"Probe #{i} @ {levelData.Probes[i].Position:F1}");
                    ImGui.TreePop();
                }

                if (levelData.Zones.Count > 0 && OpenGroup(TreeIcon.Zone, $"Zones ({levelData.Zones.Count})###lvl_zones"))
                {
                    for (var i = 0; i < levelData.Zones.Count; i++)
                        ImGui.BulletText($"Zone #{i} (prio {levelData.Zones[i].Priority}) @ {levelData.Zones[i].Position:F1}");
                    ImGui.TreePop();
                }
            }
            else
            {
                ImGui.TextDisabled("No cooked LevelRenderData loaded.");
            }

            ImGui.TreePop();
        }

        ImGui.Separator();
        ImGui.Checkbox("Group by chunk", ref _groupByChunk);

        var ecs = active.World;
        ChunkCoord? revealChunk = null;
        var revealIndex = -1;
        _flatEntities.Clear();
        _byChunk.Clear();
        _chunkOrder.Clear();

        using (ecs.Sync.EnterScope())
        {
            foreach (var id in ecs.AllEntities())
            {
                if (!MatchesFilter(ecs, id, _filter)) continue;
                if (id == reveal) revealIndex = _flatEntities.Count;
                _flatEntities.Add(id);

                if (_groupByChunk && ecs.Grid is not null && ecs.Position.TryGet(id, out var pos))
                {
                    var coord = ecs.Grid.GetChunkCoord(pos.Value, pos.Level);
                    if (!_byChunk.TryGetValue(coord, out var bucket))
                    {
                        bucket = [];
                        _byChunk[coord] = bucket;
                        _chunkOrder.Add(coord);
                    }

                    bucket.Add(id);
                    if (id == reveal) revealChunk = coord;
                }
            }

            if (revealIndex >= 0) ImGui.SetNextItemOpen(true);
            if (ImGui.TreeNodeEx($"Dynamic Entities ({_flatEntities.Count})###live_dynamic", ImGuiTreeNodeFlags.DefaultOpen))
            {
                if (_groupByChunk && _chunkOrder.Count > 0)
                {
                    _chunkOrder.Sort((a, b) =>
                    {
                        var cmp = a.X.CompareTo(b.X);
                        if (cmp != 0) return cmp;
                        cmp = a.Z.CompareTo(b.Z);
                        return cmp != 0 ? cmp : a.Y.CompareTo(b.Y);
                    });

                    foreach (var coord in _chunkOrder)
                    {
                        var bucket = _byChunk[coord];
                        if (coord == revealChunk) ImGui.SetNextItemOpen(true);
                        if (!ImGui.TreeNode($"Chunk ({coord.X}, {coord.Y}, {coord.Z}) [{bucket.Count}]###chunk_{coord.X}_{coord.Y}_{coord.Z}"))
                            continue;

                        foreach (var id in bucket)
                            DrawEntityRow(ecs, id, reveal);

                        ImGui.TreePop();
                    }
                }
                else
                {
                    var clipper = new ImGuiListClipper();
                    clipper.Begin(_flatEntities.Count);
                    if (revealIndex >= 0) clipper.IncludeItemByIndex(revealIndex);
                    while (clipper.Step())
                    {
                        for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                            DrawEntityRow(ecs, _flatEntities[i], reveal);
                    }

                    clipper.End();
                }

                ImGui.TreePop();
            }
        }
    }

    private static bool OpenGroup(TreeIcon icon, string label)
    {
        var open = ImGui.TreeNode($"{TreeIcons.Room}{label}");
        TreeIcons.OnTreeNode(icon);
        return open;
    }

    private void RenderGenericShadowEntities(RenderWorld shadow)
    {
        ImGui.TextDisabled("Shadow World (no document attached yet).");
        var ecs = shadow.World;
        using var sync = ecs.Sync.EnterScope();
        var count = 0;
        foreach (var id in ecs.Query(ecs.Position))
        {
            count++;
            ImGui.BulletText($"Entity #{id.Index}");
        }

        if (count == 0)
            ImGui.TextDisabled("Open a *.prefab.json or *.level.json to edit its hierarchy.");
    }

    private void DrawEntityRow(NClientEcsWorld ecs, EntityId id, EntityId reveal)
    {
        var selected = workspace.Selection.Kind == SelectionKind.LiveEntity && workspace.Selection.LiveEntity == id;
        var netLabel = ecs.NetState.TryGet(id, out var net) ? $"net {net.Id}" : "local";
        var badges = BuildBadges(ecs, id);
        var label = badges.Length > 0
            ? $"{TreeIcons.Room}#{id.Index} ({netLabel}) [{badges}]###ent_{id.Index}"
            : $"{TreeIcons.Room}#{id.Index} ({netLabel})###ent_{id.Index}";

        if (ImGui.Selectable(label, selected))
            workspace.Selection.SelectLiveEntity(id);
        if (id == reveal) ScrollToItem();
        TreeIcons.OnSelectable(TreeIcons.Of(ecs, id));
        if (!ImGui.BeginPopupContextItem($"ent_ctx_{id.Index}")) return;
        if (ImGui.MenuItem("Delete on its server", "", false, workspace.LiveTools?.CanEdit(id) == true)) workspace.LiveTools!.Delete(id);
        ImGui.EndPopup();
    }

    /// <summary>The components that tell entities apart, so not those that most have.</summary>
    private static string BuildBadges(NClientEcsWorld ecs, EntityId id)
    {
        List<string> names = [];
        if (ecs.IsOwnEntity(id)) names.Add("Own");
        foreach (var type in ComponentTypes.All)
            if (!EverywhereTypes.Contains(type.ClrType) && ecs.FindStore(type)?.Has(id) == true)
                names.Add(type.ClrType.Name);
        return string.Join(", ", names);
    }

    private static bool MatchesFilter(NClientEcsWorld ecs, EntityId id, string filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        if (id.Index.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase)) return true;
        if (ecs.NetState.TryGet(id, out var net) && net.Id.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (var type in ComponentTypes.All)
            if (type.ClrType.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) && ecs.FindStore(type)?.Has(id) == true)
                return true;
        return false;
    }
}
