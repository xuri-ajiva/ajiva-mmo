using System.Collections.Concurrent;
using System.Diagnostics;
using Engine.Common.Core.Assets;

namespace Engine.Client.Renderer.Resources;

/// <summary>How close an asset is to being drawn by this client.</summary>
public enum AssetAvailability
{
    /// <summary>Its blobs aren't known here: no level, prefab or shader set uses it.</summary>
    Unknown,

    /// <summary>Only the asset server has it.</summary>
    Remote,

    Downloading,

    /// <summary>In this client's blob cache.</summary>
    Cached,

    /// <summary>A texture or mesh on the GPU.</summary>
    Loaded,
}

/// <param name="Bytes">Size of the blobs this client needs of the asset.</param>
public readonly record struct AssetStatus(AssetAvailability Availability, u64 Bytes);

/// <summary>
/// For tools: which assets of a catalog revision are on the GPU, in the cache or only on the server. The listing has no
/// blobs, so they come from the closures of everything assets are loaded through. Checked off the render thread about
/// once a second while <see cref="Refresh"/> is called. Render thread only.
/// </summary>
public sealed class AssetInventory(AssetClient client, ILogger logger)
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(1);

    private ConcurrentDictionary<AssetId, AssetEntry> _entries = [];
    private Task<Dictionary<AssetId, AssetStatus>>? _check;
    private i64 _lastCheck;

    /// <summary>Blobs found in the cache; a client's cache never loses one while it runs. Only the check uses it.</summary>
    private readonly HashSet<BlobHash> _cached = [];

    /// <summary>Assets whose blobs are known, as of the last check.</summary>
    public IReadOnlyDictionary<AssetId, AssetStatus> Assets { get; private set; } = new Dictionary<AssetId, AssetStatus>();

    public AssetStatus this[AssetId id] => Assets.GetValueOrDefault(id);

    /// <summary>Switches to the revision of <paramref name="listing"/>.</summary>
    public void Show(AssetListing listing)
    {
        _entries = [];
        foreach (var asset in listing.Assets)
        {
            if (asset.Type is AssetType.Level or AssetType.Generator or AssetType.Prefab or AssetType.ShaderSet)
                _ = ResolveAsync(asset, listing.Revision, _entries);
        }
    }

    /// <summary>Adds assets that <see cref="Show"/> doesn't find, such as one nothing uses that was looked up by itself.</summary>
    public void Add(AssetClosure closure)
    {
        foreach (var entry in closure.Assets) _entries[entry.Id] = entry;
    }

    /// <summary>Takes over a finished check and starts the next one when it is due.</summary>
    public void Refresh(AssetResources? resources)
    {
        if (_check is { IsCompleted: true } done)
        {
            _check = null;
            if (done.IsCompletedSuccessfully) Assets = done.Result;
            else logger.LogError(done.Exception, "Checking which assets are cached failed");
        }

        if (_check is not null || Stopwatch.GetElapsedTime(_lastCheck) < RefreshInterval) return;
        _lastCheck = Stopwatch.GetTimestamp();
        var entries = _entries;
        _check = Task.Run(() => Check(entries, resources));
    }

    private Dictionary<AssetId, AssetStatus> Check(ConcurrentDictionary<AssetId, AssetEntry> entries,
        AssetResources? resources)
    {
        HashSet<BlobHash> loaded = [.. resources?.Snapshot().Select(resource => resource.Blob) ?? []];
        HashSet<BlobHash> downloading = [.. client.Downloads(i32.MaxValue).Select(download => download.Blob)];
        Dictionary<AssetId, AssetStatus> result = new(entries.Count);
        foreach (var (id, entry) in entries) result[id] = StatusOf(entry, loaded, downloading, IsCached);
        return result;

        bool IsCached(BlobHash blob)
        {
            if (_cached.Contains(blob)) return true;
            if (!client.Blobs.Contains(blob)) return false;
            _cached.Add(blob);
            return true;
        }
    }

    internal static AssetStatus StatusOf(AssetEntry entry, IReadOnlySet<BlobHash> loaded,
        IReadOnlySet<BlobHash> downloading, Func<BlobHash, bool> isCached)
    {
        // A client downloads only what it draws, so a missing collision blob doesn't make a mesh remote; the blobs with
        // its finest detail, which load last, do count. Assets without a render blob, such as prefabs, count with
        // everything they have.
        var blobs = entry.Blobs.Where(blob => (blob.Channel & AssetChannels.Render) != 0).ToList();
        if (blobs.Count == 0) blobs = [.. entry.Blobs];
        var availability =
            blobs.Any(blob => loaded.Contains(blob.Hash)) ? AssetAvailability.Loaded
            : blobs.Any(blob => downloading.Contains(blob.Hash)) ? AssetAvailability.Downloading
            : blobs.All(blob => isCached(blob.Hash)) ? AssetAvailability.Cached
            : AssetAvailability.Remote;
        return new AssetStatus(availability, blobs.Aggregate(0ul, (sum, blob) => sum + blob.Size));
    }

    private async Task ResolveAsync(AssetSummary root, u64 revision, ConcurrentDictionary<AssetId, AssetEntry> entries)
    {
        try
        {
            var closure = await client.ResolveAsync(root.Id, revision, AssetChannels.All);
            foreach (var entry in closure.Assets) entries[entry.Id] = entry;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Resolving {Type} {Name} for the asset inventory failed", root.Type, root.Name);
        }
    }
}
