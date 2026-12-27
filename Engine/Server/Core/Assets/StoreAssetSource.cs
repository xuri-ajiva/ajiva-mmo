using Engine.Common.Core.Assets;

namespace Engine.Server.Core.Assets;

/// <summary>
/// Assets straight from a store folder, read-only: for tools that render or inspect without an asset server. Reading
/// while an asset server serves the folder is safe, since stores only ever add files. Sees the revisions that existed
/// when it was created; <see cref="Follow"/> never reports new ones.
/// </summary>
public sealed class StoreAssetSource : IAssetSource
{
    private readonly DiskBlobStore _blobs;
    private readonly CatalogStore _catalogs;

    /// <exception cref="DirectoryNotFoundException">The folder doesn't exist.</exception>
    public StoreAssetSource(string folder)
    {
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException($"No asset store at {folder}.");
        _blobs = new DiskBlobStore(folder);
        _catalogs = new CatalogStore(_blobs, _blobs.Root);
    }

    public IBlobStore Blobs => _blobs;

    /// <summary>The newest revision in the store, or null if nothing was ever published.</summary>
    public AssetCatalog? Latest => _catalogs.Latest;

    /// <summary>False once something was published that this doesn't see.</summary>
    public bool IsUpToDate => new CatalogStore(_blobs, _blobs.Root).LatestRevision == _catalogs.LatestRevision;

    public Task<AssetClosure> ResolveAsync(AssetId root, u64 revision, AssetChannels channels,
        CancellationToken token = default)
    {
        var catalog = (revision == 0 ? _catalogs.Latest : _catalogs.Get(revision))
                      ?? throw new AssetLoadException($"The store {_blobs.Root} has no revision {revision}.");
        try
        {
            return Task.FromResult(catalog.ResolveClosure(root, channels));
        }
        catch (KeyNotFoundException e)
        {
            throw new AssetLoadException(e.Message);
        }
    }

    public async Task<AssetClosure> LoadAsync(AssetId root, u64 revision, AssetChannels channels,
        Func<AssetBlob, bool>? select = null, CancellationToken token = default)
    {
        var closure = await ResolveAsync(root, revision, channels, token);
        var blobs = closure.Blobs;
        if (select is not null) blobs = blobs.Where(select);
        await FetchAsync(blobs.Select(blob => blob.Hash), token);
        return closure;
    }

    public Task FetchAsync(IEnumerable<BlobHash> blobs, CancellationToken token = default)
    {
        foreach (var blob in blobs)
        {
            if (!_blobs.Contains(blob)) throw new AssetLoadException($"The store {_blobs.Root} is missing blob {blob}.");
        }

        return Task.CompletedTask;
    }

    public void Follow(IAssetRevisionListener listener)
    {
    }

    public void Unfollow(IAssetRevisionListener listener)
    {
    }
}
