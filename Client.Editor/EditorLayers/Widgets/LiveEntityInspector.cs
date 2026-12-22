using System.Diagnostics;
using System.Numerics;
using System.Text.Json.Nodes;
using Client.Editor.Assets;
using Client.Editor.Documents;
using Client.Editor.Management;
using Client.Editor.Workspace;
using Common.Assets;
using Common.Ecs;
using Hexa.NET.ImGui;
using Server.Common.Assets.Cooking;
using Server.Common.Management;

namespace Client.Editor.EditorLayers.Widgets;

/// <summary>
/// Shows every component of a live entity. With a management connection to the server that has the entity, they can be
/// changed, added and removed there; levels and prefabs don't learn of it. Render thread only.
/// </summary>
public sealed class LiveEntityInspector(EditorWorkspace workspace, ManagementClient management, AssetBrowserWidgets catalog,
    ILogger<LiveEntityInspector> logger)
{
    /// <summary>How long a field keeps what was set before it shows what the server says again, so it can arrive.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);

    private static readonly Vector4 ProblemColor = new(1f, 0.45f, 0.35f, 1f);

    /// <summary>The component being changed. What the server sends meanwhile is older, and would pull the fields back.</summary>
    private Draft? _draft;

    private readonly ComponentReader _reader = new(reference => AssetPreviewResolver.Resolve(reference, catalogContains: catalog.ContainsAsset));

    private sealed record Draft(EntityId Entity, ComponentType Type, JsonObject Fields, i64 Changed, string? Problem);

    public void Render(EntityId entity)
    {
        var ecs = workspace.LiveWorld.World;
        using var sync = ecs.Sync.EnterScope();

        if (!ecs.IsAlive(entity))
        {
            ImGui.TextDisabled($"Entity #{entity.Index} is no longer alive.");
            return;
        }

        ImGui.Text($"Live Entity #{entity.Index} (gen {entity.Generation})");
        if (ecs.IsOwnEntity(entity))
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(0.35f, 0.9f, 0.95f, 1f), "[Local Player]");
        }

        if (workspace.LiveTools is { } tools && tools.CanEdit(entity))
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("Delete")) tools.Delete(entity);
            ImGui.SetItemTooltip("Deletes it on its server. The level has it again when it loads again.");
        }

        var connected = ecs.NetState.TryGet(entity, out var net) && management.CanEdit(net.Id.Server);
        ImGui.TextDisabled(connected
            ? "Changes go to the server and are gone when the level loads again."
            : "Read-only without a management connection to its server.");
        RenderNetwork(ecs, entity);

        var types = ComponentTypes.All.Where(type => ecs.FindStore(type)?.Has(entity) == true && type != ComponentTypes.Get<NetState>())
            .OrderBy(OrderOf).ThenBy(type => type.ClrType.Name, StringComparer.Ordinal).ToArray();
        foreach (var type in types) RenderComponent(ecs, entity, type, connected);
        if (connected) RenderAdd(entity, types);

        if (_draft is { Problem: null } draft && !ImGui.IsAnyItemActive() && Stopwatch.GetElapsedTime(draft.Changed) > Settle)
            _draft = null;
    }

    private static i32 OrderOf(ComponentType type) => type.ClrType.Name switch
    {
        nameof(Position) => 0,
        nameof(Rotation) => 1,
        nameof(Scale) => 2,
        _ => 3,
    };

    private static void RenderNetwork(NClientEcsWorld ecs, EntityId entity)
    {
        if (!ecs.NetState.TryGet(entity, out var net) || !TreeIcons.Header(TreeIcon.Network, "Network")) return;
        ImGui.Text($"NetEntId:    {net.Id}");
        ImGui.Text($"CreatedTick: {net.CreatedTick}");
        if (net.DeletedTick is { } deleted) ImGui.Text($"DeletedTick: {deleted}");
        if (ecs.Grid is not null && ecs.Position.TryGet(entity, out var position))
        {
            var chunk = ecs.Grid.GetChunkCoord(position.Value, position.Level);
            ImGui.Text($"Chunk:       ({chunk.X}, {chunk.Y}, {chunk.Z})");
        }
    }

    private void RenderComponent(NClientEcsWorld ecs, EntityId entity, ComponentType type, bool connected)
    {
        var name = type.ClrType.Name;
        var whyNot = LiveEdits.WhyNotSet(type) ??
                     (ComponentInspector.CanEdit(type.ClrType) ? null : "The editor has no fields for what is in it.");
        bool open;
        if (connected && whyNot is null && LiveEdits.WhyNotRemove(type) is null)
        {
            open = JsonFields.RemovableHeader(TreeIcons.OfComponent(name), name, $"live_{name}", out var remove);
            if (remove && ecs.NetState.TryGet(entity, out var net))
            {
                management.RemoveComponent(net.Id, type);
                if (DraftOf(entity, type) is not null) _draft = null;
            }
        }
        else
        {
            open = TreeIcons.Header(TreeIcons.OfComponent(name), $"{name}###live_{name}", ImGuiTreeNodeFlags.DefaultOpen);
            if (whyNot is not null) ImGui.SetItemTooltip(whyNot);
        }

        if (!open || type.Get(ecs, entity) is not { } component) return;
        if (whyNot is not null)
        {
            foreach (var (member, memberType, read) in ComponentInspector.Members(type.ClrType))
                if (ComponentTypes.All.All(other => other.ClrType != memberType)) ImGui.TextDisabled($"{member}: {read(component)}");
            return;
        }

        var draft = DraftOf(entity, type);
        var fields = draft?.Fields ?? ComponentInspector.ToJson(component, KeyOf);
        ImGui.PushID(name);
        ImGui.BeginDisabled(!connected);
        var assets = new AssetFields(null, "", catalog, () => Change(entity, type, fields))
        {
            OpenMaterial = workspace.Materials is { } materials ? materials.ShowSelected : null,
        };
        if (ComponentInspector.DrawFields(type.ClrType, fields, assets)) Change(entity, type, fields);
        ImGui.EndDisabled();

        if (draft?.Problem is { } problem)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, ProblemColor);
            ImGui.TextWrapped(problem);
            ImGui.PopStyleColor();
            if (ImGui.SmallButton("Back to what it has")) _draft = null;
        }

        ImGui.PopID();
    }

    private void RenderAdd(EntityId entity, ComponentType[] present)
    {
        ImGui.Separator();
        if (!ImGui.BeginCombo("##add_live_component", "+ Add Component")) return;
        foreach (var type in ComponentTypes.All.Except(present).OrderBy(type => type.ClrType.Name, StringComparer.Ordinal))
        {
            if (LiveEdits.WhyNotSet(type) is not null || !ComponentInspector.CanEdit(type.ClrType)) continue;
            if (TreeIcons.Selectable(TreeIcons.OfComponent(type.ClrType.Name), type.ClrType.Name))
                Change(entity, type, ComponentInspector.CreateDefaultJson(type.ClrType));
        }

        ImGui.EndCombo();
    }

    private Draft? DraftOf(EntityId entity, ComponentType type) =>
        _draft is { } draft && draft.Entity == entity && draft.Type == type ? draft : null;

    /// <summary>Sends a component as the fields have it now, or keeps the fields with what is wrong with them.</summary>
    private void Change(EntityId entity, ComponentType type, JsonObject fields)
    {
        var problem = Send(entity, type, fields);
        _draft = new Draft(entity, type, fields, Stopwatch.GetTimestamp(), problem);
    }

    /// <returns>Why it wasn't sent, or null.</returns>
    private string? Send(EntityId entity, ComponentType type, JsonObject fields)
    {
        var ecs = workspace.LiveWorld.World;
        using var sync = ecs.Sync.EnterScope();
        if (!ecs.NetState.TryGet(entity, out var net)) return "The entity is gone.";

        try
        {
            var component = type.FromData(_reader.Read([new(type.Name, fields)], type.ClrType.Name)[0].Data);
            if (Missing(component, type.Get(ecs, entity), fields) is { } missing) return $"The catalog has no {missing}. Publish it first.";
            return management.SetComponent(net.Id, type, component) ? null : "There is no connection to its server.";
        }
        catch (InvalidDataException e)
        {
            return e.Message;
        }
    }

    /// <summary>
    /// An asset that a change brings in although servers and clients can't load it, as the fields call it. A material
    /// file is fine: it shows here without a publish.
    /// </summary>
    private string? Missing(object component, object? before, JsonObject fields)
    {
        foreach (var (name, _, read) in ComponentInspector.Members(component.GetType()))
        {
            if (read(component) is not AssetId id || id == default || catalog.ContainsAsset(id)) continue;
            if (before is not null && read(before) is AssetId had && had == id) continue;
            var reference = fields[name]!.GetValue<string>();
            if (AssetPreviewResolver.MaterialFile(reference, null) is not { } file || !File.Exists(file)) return reference;
        }

        return null;
    }

    /// <summary>The catalog's name of an asset, if that is enough to find it again.</summary>
    private string? KeyOf(AssetId id) => catalog.NameOf(id) is { } name && AssetId.FromKey(name) == id ? name : null;

    /// <summary>
    /// What the entity is drawn with, for the material panel: the project's source of the material if there is one, so a
    /// change shows on everything that uses it.
    /// </summary>
    internal MaterialSlot? MaterialOf(EntityId entity)
    {
        var ecs = workspace.LiveWorld.World;
        Renderable renderable;
        using (ecs.Sync.EnterScope())
            if (!ecs.Renderable.TryGet(entity, out renderable)) return null;

        var folder = Path.Combine(EditorPaths.FindResourcesRoot(), "Materials");
        var path = Path.Combine(folder, "live");
        var id = renderable.Material;
        var reference = id == default ? "" : null;
        if (reference is null && catalog.NameOf(id) is { } name) reference = workspace.Materials?.SourceFrom(folder, id, name);
        return new MaterialSlot($"entity-{entity.Index}", reference ?? id.ToString(), path, null, chosen =>
        {
            var changed = renderable with { Material = AssetPreviewResolver.Resolve(chosen, path, catalogContains: catalog.ContainsAsset) };
            NetState net;
            using (ecs.Sync.EnterScope())
                if (!ecs.NetState.TryGet(entity, out net)) return;
            if (!management.SetComponent(net.Id, ComponentTypes.Get<Renderable>(), changed))
                logger.LogWarning("Can't change the material of {Entity}: there is no management connection to its server", net.Id);
        });
    }
}
