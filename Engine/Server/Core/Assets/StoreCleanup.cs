using Engine.Common.Core.Assets;

namespace Engine.Server.Core.Assets;

/// <summary>
/// Finds what a store no longer needs: old revisions, and blobs that no kept revision names. Finding only reads.
/// Deleting needs the <see cref="StoreLock"/>, because blobs of a cook that hasn't published yet look unused. Readers
/// are safe as long as they follow a kept revision.
/// </summary>
/// <param name="FirstKept">The oldest revision that stays.</param>
/// <param name="Unused">The blobs to delete, and their sizes.</param>
public sealed record StoreCleanup(u64 FirstKept, u64 Forgotten, IReadOnlyList<(BlobHash Hash, u64 Size)> Unused, i32 UsedBlobs, u64 UsedBytes)
{
    public u64 UnusedBytes => Unused.Aggregate(0ul, (sum, blob) => sum + blob.Size);

    /// <param name="keep">How many of the newest revisions stay.</param>
    /// <exception cref="InvalidDataException">A kept revision can't be read, or there is none.</exception>
    public static StoreCleanup Find(DiskBlobStore blobs, CatalogStore catalogs, u32 keep)
    {
        ArgumentOutOfRangeException.ThrowIfZero(keep);
        var latest = catalogs.LatestRevision;
        if (latest == 0) throw new InvalidDataException($"{catalogs.Folder} has no revision, so nothing says what is in use.");

        var firstKept = Math.Max(catalogs.FirstRevision, latest > keep ? latest - keep + 1 : 1);
        var used = new HashSet<BlobHash>();
        for (var revision = firstKept; revision <= latest; revision++)
        {
            used.Add(catalogs.HashOf(revision));
            foreach (var entry in catalogs.Get(revision)!.Entries)
                used.UnionWith(entry.Blobs.Select(blob => blob.Hash));
        }

        var stored = blobs.Enumerate().Select(hash => (Hash: hash, Size: blobs.SizeOf(hash))).ToLookup(blob => used.Contains(blob.Hash));
        return new StoreCleanup(firstKept, firstKept - catalogs.FirstRevision, [.. stored[false]], stored[true].Count(),
            stored[true].Aggregate(0ul, (sum, blob) => sum + blob.Size));
    }

    /// <param name="held">The lock of this store, held since before <see cref="Find"/>.</param>
    public void Delete(DiskBlobStore blobs, CatalogStore catalogs, StoreLock held)
    {
        ArgumentNullException.ThrowIfNull(held);
        // First, so that being interrupted leaves unused blobs rather than revisions without theirs.
        catalogs.ForgetBefore(FirstKept);
        foreach (var (hash, _) in Unused) blobs.Delete(hash);
    }
}
