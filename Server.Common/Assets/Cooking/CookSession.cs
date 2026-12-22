using Common.Assets;

namespace Server.Common.Assets.Cooking;

/// <summary>
/// Collects the entries of one cook and writes their blobs to a store. A blob the store already has is checked
/// against its hash but not written again, so re-cooking unchanged sources costs no disk writes.
/// </summary>
public sealed class CookSession(IBlobStore store)
{
    private readonly Dictionary<AssetId, AssetEntry> _entries = [];

    public IBlobStore Store { get; } = store;
    public IReadOnlyCollection<AssetEntry> Entries => _entries.Values;
    public u64 BytesWritten { get; private set; }

    public bool Contains(AssetId id) => _entries.ContainsKey(id);

    public AssetBlob WriteBlob(AssetChannels channel, u64 variant, ReadOnlySpan<u8> content)
    {
        var packed = BlobContent.Pack(content);
        var bytes = packed ?? content;
        var hash = BlobHash.Compute(bytes);
        if (!Store.Contains(hash))
        {
            using var writer = Store.OpenWrite(hash);
            writer.Write(bytes);
            writer.Commit();
            BytesWritten += (u64)bytes.Length;
        }

        return new AssetBlob(channel, variant, hash, (u64)bytes.Length, packed is null ? 0 : (u64)content.Length);
    }

    public void Add(AssetEntry entry)
    {
        if (!_entries.TryAdd(entry.Id, entry))
            throw new InvalidOperationException($"Asset {entry.Name} ({entry.Id}) was cooked twice.");
    }

    /// <summary>
    /// The next revision: <paramref name="previous"/> with this session's entries added or replacing those with the
    /// same id.
    /// </summary>
    public AssetCatalog BuildCatalog(AssetCatalog? previous)
    {
        var kept = previous?.Entries.Where(entry => !_entries.ContainsKey(entry.Id)) ?? [];
        return new AssetCatalog((previous?.Revision ?? 0) + 1, [.. kept, .. _entries.Values]);
    }
}
