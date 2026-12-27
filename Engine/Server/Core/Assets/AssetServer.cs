using Engine.Common.Core.Assets;
using Engine.Common.Core.Networking.Rpc;

namespace Engine.Server.Core.Assets;

/// <summary>
/// The asset server: hands out catalog closures and blobs from one store, and turns publishes into new catalog
/// revisions. Independent of how it is hosted; <see cref="AssetServerHost"/> serves it over Link, and each connection
/// gets an <see cref="AssetServerSession"/>. Thread-safe.
/// </summary>
public sealed class AssetServer(IBlobStore blobs, CatalogStore catalogs, ILogger<AssetServer> logger)
{
    private readonly Lock _publishLock = new();
    private readonly Lock _followersLock = new();
    private readonly HashSet<AssetServerSession> _followers = [];

    public IBlobStore Blobs { get; } = blobs;
    public CatalogStore Catalogs { get; } = catalogs;
    internal ILogger Logger { get; } = logger;

    /// <param name="connection">Where the session's callbacks go.</param>
    /// <param name="canPublish">Whether the peer holds the Management role.</param>
    public AssetServerSession CreateSession(IRpcContext connection, bool canPublish) => new(this, connection, canPublish);

    /// <summary>
    /// Makes the next revision: the latest with <paramref name="upserts"/> added or replaced and
    /// <paramref name="removals"/> removed. Every blob the upserts name must already be in the store.
    /// </summary>
    /// <exception cref="InvalidOperationException"><paramref name="baseRevision"/> is no longer the latest.</exception>
    /// <exception cref="InvalidDataException">The result is not a valid catalog, or a blob is missing.</exception>
    public AssetCatalog Publish(u64 baseRevision, IReadOnlyList<AssetEntry> upserts, IReadOnlyList<AssetId> removals)
    {
        AssetCatalog catalog;
        AssetId[] changed;
        lock (_publishLock)
        {
            if (Catalogs.LatestRevision != baseRevision)
                throw new InvalidOperationException(
                    $"The publish is based on revision {baseRevision}, but the latest is {Catalogs.LatestRevision}.");

            var latest = Catalogs.Latest;
            foreach (var removal in removals)
            {
                if (latest is null || !latest.TryGet(removal, out _))
                    throw new InvalidDataException($"Asset {removal} can't be removed: it is not in the catalog.");
            }

            foreach (var blob in upserts.SelectMany(entry => entry.Blobs))
            {
                if (!Blobs.Contains(blob.Hash))
                    throw new InvalidDataException($"Blob {blob.Hash} is not in the store.");
            }

            HashSet<AssetId> replaced = [.. upserts.Select(entry => entry.Id), .. removals];
            catalog = new AssetCatalog(baseRevision + 1,
                [.. latest?.Entries.Where(entry => !replaced.Contains(entry.Id)) ?? [], .. upserts]);
            Catalogs.Publish(catalog);
            changed =
            [
                .. upserts.Where(entry => latest?.TryGet(entry.Id, out var before) != true || !entry.HasSameContent(before!))
                    .Select(entry => entry.Id),
                .. removals,
            ];
        }

        logger.LogInformation("Published revision {Revision}: {Changed} of {Upserts} assets are new or differ, {Removals} removed",
            catalog.Revision, changed.Length - removals.Count, upserts.Count, removals.Count);

        AssetServerSession[] followers;
        lock (_followersLock) followers = [.. _followers];
        foreach (var follower in followers)
            follower.NotifyRevision(catalog.Revision, changed);
        return catalog;
    }

    internal void Follow(AssetServerSession session, bool follow)
    {
        lock (_followersLock)
        {
            if (follow) _followers.Add(session);
            else _followers.Remove(session);
        }
    }
}
