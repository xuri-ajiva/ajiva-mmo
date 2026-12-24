using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using Client.Audio;
using Client.Editor.Assets;
using Client.Editor.Management;
using Client.Game;
using Client.Renderer;
using Client.Renderer.Resources;
using Common.Assets;
using Common.Assets.Generation;
using Common.Ecs;
using Common.Networking.Link;
using Hexa.NET.ImGui;
using MemoryPack;
using Server.Common.Assets;

namespace Client.Editor.EditorLayers.Widgets;

/// <summary>
/// Browses the catalog: assets listed by type, the dependency tree of the one picked (from its closure, metadata
/// only), and the decoded blob of the node selected in the tree. Only the selected asset's own blobs are fetched.
/// Shows for every asset whether it is on the GPU, cached or only on the server (<see cref="AssetInventory"/>).
/// Prefabs can be spawned, levels loaded, textures previewed and exported, and sounds played from here.
/// </summary>
public sealed class AssetBrowserWidgets(
    AssetClient client,
    Scene scene,
    ManagementClient management,
    ResourceManager loader,
    SoundAssets sounds,
    IAudio audio,
    ILogger<AssetBrowserWidgets> logger) : IEditorWidget, IDisposable
{
    /// <summary>Below the editor's working directory.</summary>
    private const string ExportFolder = "exports";

    private static readonly AssetType[] Types = Enum.GetValues<AssetType>();
    private static readonly AssetAvailability[] Availabilities = Enum.GetValues<AssetAvailability>();

    private readonly AssetInventory _inventory = new(client, logger);
    private readonly TexturePreview _preview = new(scene, loader);

    /// <summary>The listed assets that pass the filters; kept to reuse its memory.</summary>
    private readonly List<AssetSummary> _shown = [];

    /// <summary>Only assets in this state are listed; null for all.</summary>
    private AssetAvailability? _availability;

    private bool _windowOpen;
    private AssetType _type = AssetType.None;
    private string _filter = "";
    private Task<AssetListing>? _listing;
    private HashSet<AssetId> _catalogIds = [];
    private u64 _catalogRevision;

    /// <summary>The listing that replaces <see cref="_listing"/> once it arrived; the old one is shown until then.</summary>
    private Task<AssetListing>? _refresh;
    private AssetSummary _root;
    private Task<AssetClosure>? _closure;
    private Resolved? _resolved;
    private AssetId _selected;
    private Task<Detail>? _detail;

    /// <summary>The picked sound while it repeats.</summary>
    private SoundLoop? _loop;

    /// <summary>The selected texture's export; results in the written file's path.</summary>
    private Task<string>? _export;

    /// <summary>A resolved closure with what the panel derives from it, computed once instead of every frame.</summary>
    private sealed record Resolved(AssetClosure Closure, Dictionary<AssetId, AssetEntry> Entries, i64 Bytes);

    /// <summary>What the detail pane shows, built off the frame loop: labelled lines, and source text or a texture if it has any.</summary>
    private sealed record Detail(IReadOnlyList<(string Label, string Value)> Lines, string? Source, TextureBlobHeader? Texture);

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
        {
            ClearPreview();
            return;
        }

        if (ImGui.Begin("Asset Browser", ref _windowOpen))
            RenderContent();

        ImGui.End();
    }

    internal void SetTypeFilter(AssetType type) => _type = type;

    internal void ClearPreview()
    {
        _preview.Clear();
        StopLoop();
    }

    private void StopLoop()
    {
        _loop?.Dispose();
        _loop = null;
    }

    /// <summary>Whether <paramref name="id"/> is present in the most recently fetched asset catalog listing.</summary>
    internal bool ContainsAsset(AssetId id) => _catalogIds.Contains(id);

    /// <summary>
    /// A field for the key of a prefab or level, which takes one dropped from the catalog or the project's files.
    /// </summary>
    internal bool KeyField(string label, AssetType type, ref string key, f32 width = 0)
    {
        if (width != 0) ImGui.SetNextItemWidth(width);
        var changed = ImGui.InputText(label, ref key, 128);
        ImGui.SetItemTooltip($"The {type.ToString().ToLowerInvariant()}'s name in the catalog. Drop one here from the Asset Browser.");
        if (!EditorDragDrop.TryAccept(type, out var dropped) || KeyOf(dropped) is not { } known) return changed;
        key = known;
        return true;
    }

    /// <summary>The key of a prefab or level that was dragged, or null if the listing doesn't have it any more.</summary>
    internal string? KeyOf(string reference) => !AssetPreviewResolver.TryParseDirectId(reference, out var id)
        ? AssetPreviewResolver.DefaultKey(reference)
        : NameOf(id);

    /// <summary>What the listing calls an asset, or null if it doesn't have it.</summary>
    internal string? NameOf(AssetId id) => _listing is { IsCompletedSuccessfully: true } listing
        ? listing.Result.Assets.Where(asset => asset.Id == id).Select(asset => asset.Name).FirstOrDefault()
        : null;

    /// <summary>Revision number of the most recently fetched catalog listing, or 0 before the first fetch completes.</summary>
    internal u64 CatalogRevision => _catalogRevision;

    /// <summary>Keeps the cached catalog ID set up to date even when the Catalog tab is not open.</summary>
    internal void PollCatalogBackground()
    {
        if (_listing is null && _refresh is null && client.Stats.Connected)
            Refresh();
        FollowCatalog();
    }

    internal void RenderContent()
    {
        FollowCatalog();
        _inventory.Refresh(scene.Assets);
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
        if (!_listing.IsCompletedSuccessfully) return;
        _catalogIds = _listing.Result.Assets.Select(a => a.Id).ToHashSet();
        _catalogRevision = _listing.Result.Revision;
        _inventory.Show(_listing.Result);
        if (_root.Id.IsEmpty) return;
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
        ImGui.SetNextItemWidth(120);
        if (ImGui.BeginCombo("##availability", _availability?.ToString() ?? "Any state"))
        {
            if (ImGui.Selectable("Any state", _availability is null)) _availability = null;
            foreach (var availability in Availabilities)
            {
                if (ImGui.Selectable(availability.ToString(), availability == _availability)) _availability = availability;
                ImGui.SetItemTooltip(Explain(availability));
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
        _shown.Clear();
        var bytes = 0ul;
        foreach (var asset in _listing.Result.Assets)
        {
            if (_type != AssetType.None && asset.Type != _type) continue;
            if (_filter.Length > 0 && !asset.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase)) continue;
            var status = _inventory[asset.Id];
            if (_availability is { } wanted && status.Availability != wanted) continue;
            _shown.Add(asset);
            bytes += status.Bytes;
        }

        ImGui.TextDisabled($"{_shown.Count} assets, {FormatBytes(bytes)}");
        if (!ImGui.BeginTable("assets", 3,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY | ImGuiTableFlags.BordersInnerV))
            return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Name");
        ImGui.TableSetupColumn("State", ImGuiTableColumnFlags.WidthFixed, 90f);
        ImGui.TableSetupColumn("Size", ImGuiTableColumnFlags.WidthFixed, 80f);
        ImGui.TableHeadersRow();

        var clipper = new ImGuiListClipper();
        clipper.Begin(_shown.Count);
        while (clipper.Step())
        {
            for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++) RenderRow(_shown[i]);
        }

        clipper.End();
        ImGui.EndTable();
    }

    private void RenderRow(AssetSummary asset)
    {
        var status = _inventory[asset.Id];
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        if (ImGui.Selectable($"{asset.Name}##{asset.Id}", asset.Id == _root.Id, ImGuiSelectableFlags.SpanAllColumns))
            Pick(asset);
        // Pass exact 32-hex AssetId so both Shadow World preview and PrefabCooker resolve the exact catalog entry.
        EditorDragDrop.BeginSource(asset.Type, asset.Id.ToString(), asset.Name);

        ImGui.SetItemTooltip($"{asset.Type} {asset.Id}\n{Explain(status.Availability)}\nDrag onto a matching Inspector field.");
        ImGui.TableSetColumnIndex(1);
        RenderAvailability(status.Availability);
        ImGui.TableSetColumnIndex(2);
        if (status.Availability != AssetAvailability.Unknown) ImGui.TextUnformatted(FormatBytes(status.Bytes));
    }

    private static void RenderAvailability(AssetAvailability availability) => ImGui.TextColored(availability switch
    {
        AssetAvailability.Loaded => new Vector4(.5f, .9f, .5f, 1),
        AssetAvailability.Cached => new Vector4(.5f, .75f, 1, 1),
        AssetAvailability.Downloading => new Vector4(.9f, .8f, .4f, 1),
        _ => new Vector4(.6f, .6f, .6f, 1),
    }, availability.ToString());

    private static string Explain(AssetAvailability availability) => availability switch
    {
        AssetAvailability.Loaded => "On the GPU (textures and meshes).",
        AssetAvailability.Cached => "In this client's blob cache.",
        AssetAvailability.Downloading => "On its way from the asset server.",
        AssetAvailability.Remote => "Only on the asset server.",
        _ => "No level, prefab or shader set uses it. Pick it to see its state.",
    };

    private void Pick(AssetSummary asset)
    {
        StopLoop();
        _root = asset;
        _closure = client.ResolveAsync(asset.Id, _listing!.Result.Revision, AssetChannels.All);
        _resolved = null;
        Select(asset.Id);
    }

    private void Select(AssetId id)
    {
        _selected = id;
        _detail = null;
        _export = null;
        _preview.Clear();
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
        if (ImGui.SmallButton("Copy ID"))
            ImGui.SetClipboardText(_root.Id.ToString());
        ImGui.SameLine();
        if (ImGui.SmallButton("Copy name"))
            ImGui.SetClipboardText(_root.Name);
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
        if (_resolved is null)
        {
            _resolved = new Resolved(closure, closure.Assets.ToDictionary(asset => asset.Id),
                closure.Blobs.Sum(blob => (i64)blob.Size));
            _inventory.Add(closure);
        }

        var entries = _resolved.Entries;
        ImGui.TextDisabled($"{closure.Assets.Count} assets, {_resolved.Bytes / 1024} KiB");
        if (closure.Assets.Count > 1)
        {
            if (ImGui.BeginChild("tree", new Vector2(0, ImGui.GetContentRegionAvail().Y * 0.45f),
                    ImGuiChildFlags.Borders | ImGuiChildFlags.ResizeY))
                RenderNode(entries, _root.Id, AssetChannels.All, []);
            ImGui.EndChild();
        }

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
                ImGui.SetItemTooltip("Shows it in this editor only.");
                ImGui.SameLine();
                ImGui.BeginDisabled(management.ClusterState != ConnectionState.Connected);
                if (ImGui.Button("Load on cluster")) management.SwitchLevel(_root.Name, clearEntities: true);
                ImGui.EndDisabled();
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(management.ClusterState == ConnectionState.Connected
                        ? "Switches every server and connected client to it and removes the entities of the one before.\n" +
                          "Live Tools > Cluster & Network can keep them."
                        : "There is no connection to the cluster manager.");
                break;
            case AssetType.Sound:
                RenderSoundActions();
                break;
        }
    }

    private void RenderSoundActions()
    {
        var sound = sounds.Get(_root.Id);
        ImGui.BeginDisabled(sound is null);
        if (ImGui.Button("Play")) audio.Play(sound!);
        ImGui.SetItemTooltip("Plays the latest revision at full volume, as heard from up close.");
        ImGui.SameLine();
        var isLooping = _loop is not null;
        if (ImGui.Checkbox("Repeat", ref isLooping))
        {
            StopLoop();
            if (isLooping) _loop = audio.Loop(sound!);
        }

        ImGui.EndDisabled();
        if (!audio.Muted) return;
        ImGui.TextDisabled("The sound is muted.");
        ImGui.SameLine();
        if (ImGui.SmallButton("Unmute")) audio.Muted = false;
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
        ImGui.SameLine();
        RenderAvailability(_inventory[id].Availability);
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
        ImGui.SameLine();
        RenderAvailability(_inventory[entry.Id].Availability);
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

        if (_detail.Result.Texture is { } texture)
        {
            RenderExport(entry);
            _preview.Render(entry, texture);
        }

        if (!ImGui.BeginTable("detail", 2, ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable)) return;
        ImGui.TableSetupColumn("Field", ImGuiTableColumnFlags.WidthFixed, 180f);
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

    private void RenderExport(AssetEntry texture)
    {
        ImGui.BeginDisabled(_export is { IsCompleted: false });
        if (ImGui.Button("Export DDS")) _export = Task.Run(() => ExportTexture(texture));
        ImGui.EndDisabled();
        ImGui.SetItemTooltip("Writes the compressed texture with all its mips, unchanged, for image tools that read BC7.");

        switch (_export)
        {
            case { IsFaulted: true }:
                ImGui.TextColored(new Vector4(.9f, .4f, .4f, 1), _export.Exception.GetBaseException().Message);
                break;
            case { IsCompletedSuccessfully: true }:
                ImGui.SameLine();
                if (ImGui.Button("Open folder"))
                    Process.Start(new ProcessStartInfo(Path.GetDirectoryName(_export.Result)!) { UseShellExecute = true })?.Dispose();
                ImGui.TextWrapped(_export.Result);
                break;
            case not null:
                ImGui.SameLine();
                ImGui.TextDisabled("Exporting...");
                break;
        }
    }

    /// <summary>Writes a texture whose blobs are already in the cache to <see cref="ExportFolder"/>.</summary>
    private string ExportTexture(AssetEntry texture)
    {
        Directory.CreateDirectory(ExportFolder);
        // One image can be several textures, such as masks packed with different ranges; the id tells them apart.
        var name = $"{Path.GetFileNameWithoutExtension(texture.Name)}-{texture.Id.ToString()[..8]}.dds";
        var path = Path.GetFullPath(Path.Combine(ExportFolder, name));
        using var file = File.Create(path);
        DdsFile.Write(texture.Blobs, ReadAll, file);
        return path;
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
        TextureBlobHeader? texture = null;
        string Name(AssetId id) => id.IsEmpty ? "-" : names.TryGetValue(id, out var named) ? $"{named.Name} ({named.Type})" : id.ToString();

        foreach (var blob in entry.Blobs)
        {
            var bytes = ReadAll(blob);
            switch (entry.Type)
            {
                case AssetType.Prefab:
                    DescribePrefab(MemoryPackSerializer.Deserialize<PrefabData>(bytes)!, lines, Name);
                    break;
                case AssetType.Generator:
                    var generator = MemoryPackSerializer.Deserialize<GeneratorData>(bytes)!;
                    lines.Add(("Generator", generator.Generator));
                    foreach (var value in generator.Values)
                        lines.Add((value.Field, value.Assets.Count > 0
                            ? string.Join(", ", value.Assets.Select(Name))
                            : value.Number.ToString(CultureInfo.InvariantCulture)));
                    break;
                case AssetType.Material:
                    AddFields(MemoryPackSerializer.Deserialize<MaterialData>(bytes)!, "", lines, Name);
                    break;
                case AssetType.Level when (blob.Channel & AssetChannels.Render) != 0:
                    var render = MemoryPackSerializer.Deserialize<LevelRenderData>(bytes)!;
                    lines.Add(("Static instances", render.Geometry.Instances.Count.ToString(CultureInfo.InvariantCulture)));
                    lines.Add(("Static meshes", render.Geometry.Meshes.Count.ToString(CultureInfo.InvariantCulture)));
                    lines.Add(("Materials", render.Geometry.Instances.Select(i => i.Material).Distinct().Count()
                        .ToString(CultureInfo.InvariantCulture)));
                    lines.Add(("Lights", render.Lights.Count.ToString(CultureInfo.InvariantCulture)));
                    lines.Add(("Probes", render.Probes.Count.ToString(CultureInfo.InvariantCulture)));
                    lines.Add(("Zones", render.Zones.Count.ToString(CultureInfo.InvariantCulture)));
                    lines.Add(("Sub-levels", render.SubLevels.Count.ToString(CultureInfo.InvariantCulture)));
                    if (render.Geometry.Meshes.Count > 0)
                        lines.Add(("Mesh bounds (model space)",
                            $"{render.Geometry.Meshes.Aggregate(Vector3.PositiveInfinity, (min, m) => Vector3.Min(min, m.Min))} .. " +
                            $"{render.Geometry.Meshes.Aggregate(Vector3.NegativeInfinity, (max, m) => Vector3.Max(max, m.Max))}"));
                    break;
                case AssetType.Level when (blob.Channel & AssetChannels.Collision) != 0:
                    var collision = MemoryPackSerializer.Deserialize<LevelCollisionData>(bytes)!;
                    lines.Add(("Colliders", collision.Instances.Count.ToString(CultureInfo.InvariantCulture)));
                    lines.Add(("Triggers", collision.Triggers.Count.ToString(CultureInfo.InvariantCulture)));
                    lines.Add(("Physics materials", collision.Materials.Count.ToString(CultureInfo.InvariantCulture)));
                    break;
                case AssetType.Level when (blob.Channel & AssetChannels.Logic) != 0:
                    var logic = MemoryPackSerializer.Deserialize<LevelLogicData>(bytes)!;
                    lines.Add(("Spawns", logic.Spawns.Count.ToString(CultureInfo.InvariantCulture)));
                    lines.Add(("Markers", logic.Markers.Count.ToString(CultureInfo.InvariantCulture)));
                    lines.Add(("Scripts", logic.Scripts.Count.ToString(CultureInfo.InvariantCulture)));
                    lines.Add(("Preload entries", logic.Preload.Count.ToString(CultureInfo.InvariantCulture)));
                    break;
                case AssetType.Mesh when (blob.Channel & AssetChannels.Render) != 0 && blob.Variant == MeshSkinData.BlobVariant:
                    var skin = MemoryPackSerializer.Deserialize<MeshSkinData>(bytes)!;
                    lines.Add(("Skin bones", skin.Skeleton.Bones.Count.ToString(CultureInfo.InvariantCulture)));
                    lines.Add(("Skinned vertices", skin.VertexCount.ToString(CultureInfo.InvariantCulture)));
                    break;
                case AssetType.Mesh when blob.Channel == AssetChannels.Render:
                    AddFields(MeshBlobHeader.Read(bytes, blob.ContentSize), "Render ", lines, Name);
                    break;
                case AssetType.Mesh when blob.Channel == AssetChannels.Collision:
                    AddFields(CollisionBlobHeader.Read(bytes, blob.ContentSize), "Collision ", lines, Name);
                    break;
                case AssetType.SkeletalAnimation:
                    var clip = MemoryPackSerializer.Deserialize<AnimationClipData>(bytes)!;
                    lines.Add(("Duration (s)", clip.Duration.ToString("F3", CultureInfo.InvariantCulture)));
                    lines.Add(("Channels", clip.Channels.Count.ToString(CultureInfo.InvariantCulture)));
                    lines.Add(("Keyframes", clip.Channels.Sum(c => c.Positions.Length + c.Rotations.Length + c.Scales.Length)
                        .ToString(CultureInfo.InvariantCulture)));
                    break;
                case AssetType.Texture when blob.Variant != 0:
                    break; // a large mip, which the first blob describes
                case AssetType.Texture:
                    texture = TextureBlobHeader.Read(bytes, blob.ContentSize);
                    AddFields(texture, "", lines, Name);
                    break;
                case AssetType.Sound:
                    var sound = SoundBlobHeader.Read(bytes);
                    lines.Add(("Duration (s)", ((f64)sound.Frames / sound.SampleRate).ToString("F3", CultureInfo.InvariantCulture)));
                    AddFields(sound, "", lines, Name);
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

        return new Detail(lines, source, texture);
    }

    private u8[] ReadAll(AssetBlob blob) => BlobContent.Read(client.Blobs, blob);

    private static string FormatBytes(u64 bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KiB",
        _ => $"{bytes / (1024.0 * 1024):0.0} MiB",
    };

    public void Dispose()
    {
        StopLoop();
        _preview.Dispose();
    }

    private static void DescribePrefab(PrefabData prefab, List<(string, string)> lines, Func<AssetId, string> name)
    {
        for (var i = 0; i < prefab.Entities.Count; i++)
        {
            var entity = prefab.Entities[i];
            lines.Add(($"Entity {i}", entity.Parent < 0 ? "root" : $"child of entity {entity.Parent}"));
            if (!entity.Prefab.IsEmpty) lines.Add(("  Prefab", name(entity.Prefab)));
            foreach (var component in entity.Components)
            {
                if (ComponentTypes.Find(component.Type) is not { Serializable: true } type)
                {
                    lines.Add(($"  {component.Type}", "unknown component type"));
                    continue;
                }

                AddFields(type.FromData(component.Data), $"  {type.Name[(type.Name.LastIndexOf('.') + 1)..]}.", lines, name);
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
}
