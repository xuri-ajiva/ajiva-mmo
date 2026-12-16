using System.Globalization;
using System.Numerics;
using System.Reflection;
using Client.Editor.Management;
using Client.Renderer;
using Common.Assets;
using Common.Ecs;
using Hexa.NET.ImGui;
using MemoryPack;

namespace Client.Editor.EditorLayers.Widgets;

/// <summary>
/// Browses the catalog: assets listed by type, the dependency tree of the one picked (from its closure, metadata
/// only), and the decoded blob of the node selected in the tree. Only the selected asset's own blobs are fetched.
/// Prefabs can be spawned and levels loaded from here.
/// </summary>
public class AssetBrowserWidgets(AssetClient client, Scene scene, ManagementClient management) : IEditorWidget
{
    private static readonly AssetType[] Types = Enum.GetValues<AssetType>();

    private bool _windowOpen;
    private AssetType _type = AssetType.None;
    private string _filter = "";
    private Task<AssetListing>? _listing;

    /// <summary>The listing that replaces <see cref="_listing"/> once it arrived; the old one is shown until then.</summary>
    private Task<AssetListing>? _refresh;
    private AssetSummary _root;
    private Task<AssetClosure>? _closure;
    private Resolved? _resolved;
    private AssetId _selected;
    private Task<Detail>? _detail;

    /// <summary>A resolved closure with what the panel derives from it, computed once instead of every frame.</summary>
    private sealed record Resolved(AssetClosure Closure, Dictionary<AssetId, AssetEntry> Entries, i64 Bytes);

    /// <summary>What the detail pane shows, built off the frame loop: labelled lines, and source text if it has any.</summary>
    private sealed record Detail(IReadOnlyList<(string Label, string Value)> Lines, string? Source);

    public void RenderMenu()
    {
        if (!ImGui.BeginMenu("Assets"))
            return;
        if (ImGui.MenuItem("Asset Browser", string.Empty, ref _windowOpen) && _windowOpen && _listing is null)
            Refresh();
        ImGui.EndMenu();
    }

    public void Render()
    {
        if (!_windowOpen)
            return;

        FollowCatalog();
        if (ImGui.Begin("Asset Browser", ref _windowOpen))
        {
            RenderToolbar();
            if (ImGui.BeginChild("list", new Vector2(ImGui.GetContentRegionAvail().X * 0.35f, 0),
                    ImGuiChildFlags.Borders | ImGuiChildFlags.ResizeX))
                RenderList();
            ImGui.EndChild();
            ImGui.SameLine();
            if (ImGui.BeginChild("selection", Vector2.Zero, ImGuiChildFlags.Borders))
                RenderSelection();
            ImGui.EndChild();
        }

        ImGui.End();
    }

    private void Refresh() => _refresh = client.ListAsync(AssetType.None);

    /// <summary>Lists again when a newer revision was published, and shows the selected asset as it is there.</summary>
    private void FollowCatalog()
    {
        if (_refresh is null && _listing is { IsCompletedSuccessfully: true } shown &&
            client.LatestRevision > shown.Result.Revision)
            Refresh();
        if (_refresh is null) return;
        if (!_refresh.IsCompleted)
        {
            _listing ??= _refresh;
            return;
        }

        _listing = _refresh;
        _refresh = null;
        if (_root.Id.IsEmpty || !_listing.IsCompletedSuccessfully) return;
        var selected = _selected;
        _root = _listing.Result.Assets.FirstOrDefault(asset => asset.Id == _root.Id);
        if (_root.Id.IsEmpty) return;
        Pick(_root);
        Select(selected);
    }

    private void RenderToolbar()
    {
        ImGui.SetNextItemWidth(120);
        if (ImGui.BeginCombo("##type", _type == AssetType.None ? "All types" : _type.ToString()))
        {
            foreach (var type in Types)
            {
                if (ImGui.Selectable(type == AssetType.None ? "All types" : type.ToString(), type == _type))
                    _type = type;
            }

            ImGui.EndCombo();
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(200);
        ImGui.InputTextWithHint("##filter", "filter by name", ref _filter, 128);
        ImGui.SameLine();
        if (ImGui.Button("Refresh")) Refresh();
        ImGui.SameLine();
        ImGui.TextDisabled(_listing switch
        {
            null => "",
            { IsCompletedSuccessfully: true } done => $"revision {done.Result.Revision}",
            { IsFaulted: true } failed => failed.Exception.GetBaseException().Message,
            _ => client.Stats.Connected ? "listing..." : "waiting for the asset server...",
        });
    }

    private void RenderList()
    {
        if (_listing is not { IsCompletedSuccessfully: true }) return;
        foreach (var asset in _listing.Result.Assets)
        {
            if (_type != AssetType.None && asset.Type != _type) continue;
            if (_filter.Length > 0 && !asset.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase)) continue;
            if (ImGui.Selectable($"{asset.Name}##{asset.Id}", asset.Id == _root.Id))
                Pick(asset);
            ImGui.SetItemTooltip($"{asset.Type} {asset.Id}");
        }
    }

    private void Pick(AssetSummary asset)
    {
        _root = asset;
        _closure = client.ResolveAsync(asset.Id, _listing!.Result.Revision, AssetChannels.All);
        _resolved = null;
        Select(asset.Id);
    }

    private void Select(AssetId id)
    {
        _selected = id;
        _detail = null;
    }

    private void RenderSelection()
    {
        if (_root.Id.IsEmpty)
        {
            ImGui.TextDisabled("Pick an asset on the left.");
            return;
        }

        ImGui.Text($"{_root.Type} {_root.Name}");
        ImGui.SameLine();
        RenderActions();
        ImGui.Separator();

        switch (_closure)
        {
            case { IsFaulted: true }:
                ImGui.TextColored(new Vector4(.9f, .4f, .4f, 1), _closure.Exception.GetBaseException().Message);
                return;
            case not { IsCompletedSuccessfully: true }:
                ImGui.TextDisabled("Resolving...");
                return;
        }

        var closure = _closure.Result;
        _resolved ??= new Resolved(closure, closure.Assets.ToDictionary(asset => asset.Id),
            closure.Blobs.Sum(blob => (i64)blob.Size));
        var entries = _resolved.Entries;
        ImGui.TextDisabled($"{closure.Assets.Count} assets, {_resolved.Bytes / 1024} KiB");
        if (ImGui.BeginChild("tree", new Vector2(0, ImGui.GetContentRegionAvail().Y * 0.45f),
                ImGuiChildFlags.Borders | ImGuiChildFlags.ResizeY))
            RenderNode(entries, _root.Id, AssetChannels.All, []);
        ImGui.EndChild();

        if (!entries.TryGetValue(_selected, out var selected)) return;
        _detail ??= Task.Run(() => LoadDetailAsync(selected, entries));
        RenderDetail(selected);
    }

    private void RenderActions()
    {
        switch (_root.Type)
        {
            case AssetType.Prefab:
                if (ImGui.Button("Spawn test grid"))
                    management.SpawnTestEntities(_root.Id, _listing!.Result.Revision);
                ImGui.SetItemTooltip("Spawns it on the test area of every worker, at this listing's revision.");
                break;
            case AssetType.Level:
                if (ImGui.Button("Load")) scene.LoadLevel(_root.Name);
                break;
        }
    }

    /// <param name="path">The ids above this node; a dependency cycle stops here instead of recursing forever.</param>
    private void RenderNode(Dictionary<AssetId, AssetEntry> entries, AssetId id, AssetChannels channels,
        HashSet<AssetId> path)
    {
        if (!entries.TryGetValue(id, out var entry))
        {
            ImGui.TextDisabled($"{id} (not in the closure)");
            return;
        }

        var leaf = entry.Dependencies.Count == 0 || path.Contains(id);
        var flags = ImGuiTreeNodeFlags.SpanAvailWidth | ImGuiTreeNodeFlags.OpenOnArrow |
                    (leaf ? ImGuiTreeNodeFlags.Leaf : ImGuiTreeNodeFlags.None) |
                    (id == _selected ? ImGuiTreeNodeFlags.Selected : ImGuiTreeNodeFlags.None) |
                    (path.Count == 0 ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None);
        var label = channels == AssetChannels.All
            ? $"{entry.Type} {entry.Name}##{id}{path.Count}"
            : $"{entry.Type} {entry.Name}  [{channels}]##{id}{path.Count}";
        var open = ImGui.TreeNodeEx(label, flags);
        if (ImGui.IsItemClicked() && !ImGui.IsItemToggledOpen()) Select(id);
        if (!open) return;

        if (!leaf)
        {
            path.Add(id);
            foreach (var dependency in entry.Dependencies)
                RenderNode(entries, dependency.Id, dependency.Channels, path);
            path.Remove(id);
        }

        ImGui.TreePop();
    }

    private void RenderDetail(AssetEntry entry)
    {
        ImGui.Text($"{entry.Type} {entry.Name}");
        ImGui.TextDisabled(entry.Id.ToString());
        foreach (var blob in entry.Blobs)
            ImGui.TextDisabled($"{blob.Channel} blob, variant {blob.Variant:x}, {blob.Size} bytes, {blob.Hash}");
        ImGui.Separator();

        switch (_detail)
        {
            case { IsFaulted: true }:
                ImGui.TextColored(new Vector4(.9f, .4f, .4f, 1), _detail.Exception.GetBaseException().Message);
                return;
            case not { IsCompletedSuccessfully: true }:
                ImGui.TextDisabled("Fetching...");
                return;
        }

        if (!ImGui.BeginTable("detail", 2, ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable)) return;
        ImGui.TableSetupColumn("Field", ImGuiTableColumnFlags.WidthFixed, 180);
        ImGui.TableSetupColumn("Value");
        foreach (var (label, value) in _detail.Result.Lines)
        {
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            ImGui.TextUnformatted(label);
            ImGui.TableSetColumnIndex(1);
            ImGui.TextWrapped(value);
        }

        ImGui.EndTable();
        if (_detail.Result.Source is { } source) RenderSource(source);
    }

    private static void RenderSource(string source)
    {
        if (ImGui.Button("Copy source")) ImGui.SetClipboardText(source);
        // Fills what is left of the pane, but stays usable when the table leaves almost nothing.
        var height = Math.Max(ImGui.GetContentRegionAvail().Y, 200);
        if (ImGui.BeginChild("source", new Vector2(0, height), ImGuiChildFlags.Borders,
                ImGuiWindowFlags.HorizontalScrollbar))
            ImGui.TextUnformatted(source);
        ImGui.EndChild();
    }

    private async Task<Detail> LoadDetailAsync(AssetEntry entry, Dictionary<AssetId, AssetEntry> names)
    {
        await client.FetchAsync(entry.Blobs.Select(blob => blob.Hash));
        List<(string, string)> lines = [];
        string? source = null;
        string Name(AssetId id) => id.IsEmpty ? "-" : names.TryGetValue(id, out var named) ? $"{named.Name} ({named.Type})" : id.ToString();

        foreach (var blob in entry.Blobs)
        {
            var bytes = ReadAll(blob);
            switch (entry.Type)
            {
                case AssetType.Prefab:
                    DescribePrefab(MemoryPackSerializer.Deserialize<PrefabData>(bytes)!, lines, Name);
                    break;
                case AssetType.Material:
                    AddFields(MemoryPackSerializer.Deserialize<MaterialData>(bytes)!, "", lines, Name);
                    break;
                case AssetType.Level:
                    var level = MemoryPackSerializer.Deserialize<StaticScene>(bytes)!;
                    lines.Add(("Instances", level.Instances.Count.ToString(CultureInfo.InvariantCulture)));
                    lines.Add(("Meshes", level.Meshes.Count.ToString(CultureInfo.InvariantCulture)));
                    lines.Add(("Materials", level.Instances.Select(i => i.Material).Distinct().Count()
                        .ToString(CultureInfo.InvariantCulture)));
                    if (level.Meshes.Count > 0)
                        lines.Add(("Mesh bounds (model space)",
                            $"{level.Meshes.Aggregate(Vector3.PositiveInfinity, (min, m) => Vector3.Min(min, m.Min))} .. " +
                            $"{level.Meshes.Aggregate(Vector3.NegativeInfinity, (max, m) => Vector3.Max(max, m.Max))}"));
                    break;
                case AssetType.Mesh when blob.Channel == AssetChannels.Render:
                    AddFields(MeshBlobHeader.Read(bytes, blob.Size), "Render ", lines, Name);
                    break;
                case AssetType.Mesh when blob.Channel == AssetChannels.Collision:
                    AddFields(CollisionBlobHeader.Read(bytes, blob.Size), "Collision ", lines, Name);
                    break;
                case AssetType.Texture:
                    AddFields(TextureBlobHeader.Read(bytes, blob.Size), "", lines, Name);
                    break;
                case AssetType.Shader:
                    var shader = MemoryPackSerializer.Deserialize<ShaderData>(bytes)!;
                    lines.Add(("Class", shader.Name));
                    lines.Add(("Interface hash", shader.InterfaceHash.ToString("x16", CultureInfo.InvariantCulture)));
                    source = shader.Wgsl;
                    break;
                default:
                    lines.Add(($"{blob.Channel} blob", "no decoder for this asset type"));
                    break;
            }
        }

        return new Detail(lines, source);
    }

    private u8[] ReadAll(AssetBlob blob)
    {
        using var stream = client.Blobs.OpenRead(blob.Hash)
                           ?? throw new AssetLoadException($"Blob {blob.Hash} is not in the cache.");
        var bytes = new u8[blob.Size];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static void DescribePrefab(PrefabData prefab, List<(string, string)> lines, Func<AssetId, string> name)
    {
        for (var i = 0; i < prefab.Entities.Count; i++)
        {
            var entity = prefab.Entities[i];
            lines.Add(($"Entity {i}", entity.Parent < 0 ? "root" : $"child of entity {entity.Parent}"));
            var world = new CapturingWorld();
            foreach (var component in entity.Components)
            {
                if (ComponentTypes.Find(component.Type) is not { Apply: { } apply } type)
                {
                    lines.Add(($"  {component.Type}", "unknown component type"));
                    continue;
                }

                world.Captured = null;
                apply(world, default, component.Data);
                AddFields(world.Captured!, $"  {type.Name[(type.Name.LastIndexOf('.') + 1)..]}.", lines, name);
            }
        }
    }

    /// <summary>Public fields and properties of <paramref name="value"/>, one line each.</summary>
    private static void AddFields(object value, string prefix, List<(string, string)> lines, Func<AssetId, string> name)
    {
        var type = value.GetType();
        var members = type.GetFields(BindingFlags.Public | BindingFlags.Instance)
            .Select(field => (field.Name, Value: field.GetValue(value)))
            .Concat(type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(property => property.GetIndexParameters().Length == 0 &&
                                   property.GetCustomAttribute<MemoryPackIgnoreAttribute>() is null &&
                                   property.Name != "EqualityContract")
                .Select(property => (property.Name, Value: property.GetValue(value))));
        foreach (var (member, memberValue) in members)
            lines.Add(($"{prefix}{member}", memberValue switch
            {
                AssetId id => name(id),
                TextureRef texture => texture.IsEmpty ? "-" : $"{name(texture.Texture)}, UV set {texture.TexCoord}",
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                null => "null",
                _ => memberValue.ToString() ?? "",
            }));
    }

    /// <summary>Receives the one component a prefab entry applies, so its fields can be shown.</summary>
    private sealed class CapturingWorld : IGameWorld
    {
        public object? Captured;

        public EntityId CreateEntity() => throw new NotSupportedException();

        public void SetComponent<T>(EntityId id, T component) where T : struct, IComponent => Captured = component;
    }
}
