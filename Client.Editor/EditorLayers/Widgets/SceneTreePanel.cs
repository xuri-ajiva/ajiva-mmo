using System.Numerics;
using Client.Editor.Workspace;
using Client.Renderer;
using Common.Ecs;
using Common.SpacialPartitioning;
using Hexa.NET.ImGui;

namespace Client.Editor.EditorLayers.Widgets;

/// <summary>
/// Unified Scene Tree (Hierarchy) panel. In the Live World it shows static level items and a virtualized, filterable
/// Dynamic Entities list (grouped by chunk or flat); in Shadow Worlds it shows the editable document hierarchy.
/// </summary>
public sealed class SceneTreePanel(EditorWorkspace workspace) : IEditorWidget
{
    private bool _windowOpen = true;
    private string _filter = "";
    private bool _groupByChunk = true;

    private readonly List<EntityId> _flatEntities = [];
    private readonly Dictionary<ChunkCoord, List<EntityId>> _byChunk = [];
    private readonly List<ChunkCoord> _chunkOrder = [];

    /// <summary>Optional hook for E3/E4 document editors to draw the editable node tree of a Shadow World.</summary>
    public Action<RenderWorld, string>? RenderShadowTree { get; set; }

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

            if (world.IsLive)
                RenderLiveTree(world);
            else if (RenderShadowTree is not null)
                RenderShadowTree(world, _filter);
            else
                RenderGenericShadowEntities(world);
        }

        ImGui.End();
    }

    private void RenderLiveTree(RenderWorld active)
    {
        var levelData = active.Scene.CurrentLevelData;
        var levelStatus = active.Scene.AssetLevel;
        var levelLabel = levelStatus is not null
            ? $"Level: {levelStatus.Level} (rev {levelStatus.Revision})###live_level"
            : "Level (none)###live_level";

        if (ImGui.TreeNodeEx(levelLabel, ImGuiTreeNodeFlags.DefaultOpen))
        {
            if (levelData is not null)
            {
                ImGui.BulletText($"Static meshes: {active.Scene.RenderableInstances.Meshes.Count}");
                if (levelData.Lights.Count > 0 && ImGui.TreeNode($"Lights ({levelData.Lights.Count})###lvl_lights"))
                {
                    for (var i = 0; i < levelData.Lights.Count; i++)
                        ImGui.BulletText($"{levelData.Lights[i].Kind} #{i} @ {levelData.Lights[i].Position:F1}");
                    ImGui.TreePop();
                }

                if (levelData.Probes.Count > 0 && ImGui.TreeNode($"Probes ({levelData.Probes.Count})###lvl_probes"))
                {
                    for (var i = 0; i < levelData.Probes.Count; i++)
                        ImGui.BulletText($"Probe #{i} @ {levelData.Probes[i].Position:F1}");
                    ImGui.TreePop();
                }

                if (levelData.Zones.Count > 0 && ImGui.TreeNode($"Zones ({levelData.Zones.Count})###lvl_zones"))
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
        _flatEntities.Clear();
        _byChunk.Clear();
        _chunkOrder.Clear();

        using (ecs.Sync.EnterScope())
        {
            foreach (var id in ecs.Query(ecs.Position))
            {
                if (!MatchesFilter(ecs, id, _filter)) continue;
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
                }
            }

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
                        if (!ImGui.TreeNode($"Chunk ({coord.X}, {coord.Y}, {coord.Z}) [{bucket.Count}]###chunk_{coord.X}_{coord.Y}_{coord.Z}"))
                            continue;

                        foreach (var id in bucket)
                            DrawEntityRow(ecs, id);

                        ImGui.TreePop();
                    }
                }
                else
                {
                    var clipper = new ImGuiListClipper();
                    clipper.Begin(_flatEntities.Count);
                    while (clipper.Step())
                    {
                        for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                            DrawEntityRow(ecs, _flatEntities[i]);
                    }

                    clipper.End();
                }

                ImGui.TreePop();
            }
        }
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

    private void DrawEntityRow(NClientEcsWorld ecs, EntityId id)
    {
        var selected = workspace.Selection.Kind == SelectionKind.LiveEntity && workspace.Selection.LiveEntity == id;
        var netLabel = ecs.NetState.TryGet(id, out var net) ? $"net {net.Id}" : "local";
        var badges = BuildBadges(ecs, id);
        var label = badges.Length > 0
            ? $"#{id.Index} ({netLabel}) [{badges}]###ent_{id.Index}"
            : $"#{id.Index} ({netLabel})###ent_{id.Index}";

        if (ImGui.Selectable(label, selected))
            workspace.Selection.SelectLiveEntity(id);
    }

    private static string BuildBadges(NClientEcsWorld ecs, EntityId id)
    {
        Span<char> buf = stackalloc char[64];
        var len = 0;
        if (ecs.IsOwnEntity(id)) Append(ref buf, ref len, "Own");
        if (ecs.Store<RigidBody>().Has(id)) Append(ref buf, ref len, "Body");
        if (ecs.Store<Destructible>().Has(id)) Append(ref buf, ref len, "Destruct");
        if (ecs.Store<LoosePart>().Has(id)) Append(ref buf, ref len, "Loose");
        if (ecs.PointLight.Has(id)) Append(ref buf, ref len, "Light");
        if (ecs.Animator.Has(id)) Append(ref buf, ref len, "Anim");
        return len == 0 ? "" : new string(buf[..len]);

        static void Append(ref Span<char> dst, ref i32 n, ReadOnlySpan<char> tag)
        {
            if (n > 0 && n + 1 < dst.Length) dst[n++] = ',';
            var copy = Math.Min(tag.Length, dst.Length - n);
            tag[..copy].CopyTo(dst[n..]);
            n += copy;
        }
    }

    private static bool MatchesFilter(NClientEcsWorld ecs, EntityId id, string filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        if (id.Index.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase)) return true;
        if (ecs.NetState.TryGet(id, out var net) && net.Id.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase))
            return true;
        if (BuildBadges(ecs, id).Contains(filter, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
