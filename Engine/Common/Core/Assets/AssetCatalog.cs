using System.Collections.Frozen;
using MemoryPack;

namespace Engine.Common.Core.Assets;

/// <summary>
/// One revision of the catalog: every asset with its blobs and dependencies. Immutable; a publish makes a new revision
/// with a higher number. The constructor checks that every dependency exists and that there are no cycles, so a
/// closure can always be resolved.
/// </summary>
[MemoryPackable]
public sealed partial class AssetCatalog
{
    [MemoryPackIgnore] private readonly FrozenDictionary<AssetId, AssetEntry> _byId;

    /// <exception cref="InvalidDataException">
    /// An empty or duplicate id, a dependency that isn't in the catalog, or a dependency cycle.
    /// </exception>
    [MemoryPackConstructor]
    public AssetCatalog(u64 revision, IReadOnlyList<AssetEntry> entries)
    {
        Revision = revision;
        Entries = [.. entries];

        var byId = new Dictionary<AssetId, AssetEntry>(Entries.Count);
        foreach (var entry in Entries)
        {
            if (entry.Id.IsEmpty)
                throw new InvalidDataException($"Asset '{entry.Name}' has no id.");
            if (!byId.TryAdd(entry.Id, entry))
                throw new InvalidDataException($"Asset id {entry.Id} is used by '{byId[entry.Id].Name}' and '{entry.Name}'.");
        }

        _byId = byId.ToFrozenDictionary();
        ThrowOnMissingOrCyclicDependencies();
    }

    public u64 Revision { get; }

    public IReadOnlyList<AssetEntry> Entries { get; }

    public bool TryGet(AssetId id, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out AssetEntry? entry) =>
        _byId.TryGetValue(id, out entry);

    /// <summary>
    /// <paramref name="root"/> and everything it needs for <paramref name="channels"/>, each asset once, dependencies
    /// before the assets that need them. Entries are filtered to the blobs and dependencies of those channels; the
    /// root is included even if none of its blobs match. Variants are not chosen here.
    /// </summary>
    /// <exception cref="KeyNotFoundException"><paramref name="root"/> is not in this revision.</exception>
    public AssetClosure ResolveClosure(AssetId root, AssetChannels channels)
    {
        if (!_byId.TryGetValue(root, out var rootEntry))
            throw new KeyNotFoundException($"Asset {root} is not in catalog revision {Revision}.");

        var ordered = new List<AssetEntry>();
        var visited = new HashSet<AssetId> { root };
        // Iterative post-order walk: an entry is emitted once all its dependencies are.
        var stack = new Stack<(AssetEntry Entry, i32 NextDependency)>();
        stack.Push((rootEntry.Filter(channels), 0));
        while (stack.Count > 0)
        {
            var (entry, next) = stack.Pop();
            if (next < entry.Dependencies.Count)
            {
                stack.Push((entry, next + 1));
                var dependency = entry.Dependencies[next].Id;
                if (visited.Add(dependency))
                    stack.Push((_byId[dependency].Filter(channels), 0));
                continue;
            }

            ordered.Add(entry);
        }

        return new AssetClosure(Revision, root, channels, ordered);
    }

    private void ThrowOnMissingOrCyclicDependencies()
    {
        // 1 = on the current path, 2 = done.
        var state = new Dictionary<AssetId, u8>(_byId.Count);
        var stack = new Stack<(AssetEntry Entry, i32 NextDependency)>();
        foreach (var start in Entries)
        {
            if (!state.TryAdd(start.Id, 1)) continue;
            stack.Push((start, 0));
            while (stack.Count > 0)
            {
                var (entry, next) = stack.Pop();
                if (next == entry.Dependencies.Count)
                {
                    state[entry.Id] = 2;
                    continue;
                }

                stack.Push((entry, next + 1));
                var id = entry.Dependencies[next].Id;
                if (!_byId.TryGetValue(id, out var dependency))
                    throw new InvalidDataException($"Asset '{entry.Name}' ({entry.Id}) depends on {id}, which is not in the catalog.");

                switch (state.GetValueOrDefault(id))
                {
                    case 1:
                        throw new InvalidDataException($"Asset '{entry.Name}' ({entry.Id}) is part of a dependency cycle through {id}.");
                    case 0:
                        state[id] = 1;
                        stack.Push((dependency, 0));
                        break;
                }
            }
        }
    }
}

/// <summary>
/// What a consumer needs for one root at one revision: the filtered entries, dependencies first. This is what gets
/// sent to a client or worker, which then fetches the blobs it doesn't have.
/// </summary>
[MemoryPackable]
public sealed partial record AssetClosure(u64 Revision, AssetId Root, AssetChannels Channels, IReadOnlyList<AssetEntry> Assets)
{
    /// <summary>Every blob of the closure, each hash once.</summary>
    public IEnumerable<AssetBlob> Blobs => Assets.SelectMany(asset => asset.Blobs).DistinctBy(blob => blob.Hash);

    /// <summary>
    /// Whether a revision that changed <paramref name="changed"/> (null = unknown, see
    /// <see cref="IAssetRevisionListener"/>) may resolve to a different closure. A dependency can only come or go
    /// through an asset that is in the closure already.
    /// </summary>
    public bool IsAffectedBy(IReadOnlySet<AssetId>? changed) =>
        changed is null || Assets.Any(asset => changed.Contains(asset.Id));

    /// <summary>Whether both hold the same assets with the same blobs, whatever their revisions.</summary>
    public bool HasSameContent(AssetClosure other)
    {
        if (Root != other.Root || Assets.Count != other.Assets.Count) return false;
        var others = other.Assets.ToDictionary(asset => asset.Id);
        return Assets.All(asset => others.TryGetValue(asset.Id, out var match) && asset.HasSameContent(match));
    }
}
