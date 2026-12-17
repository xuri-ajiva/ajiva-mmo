using System.Globalization;
using Common.Assets;
using MemoryPack;

namespace Server.Common.Assets;

/// <summary>
/// Every catalog revision of a blob store. Catalogs are stored as blobs themselves; the file <c>revisions</c> in
/// <see cref="Folder"/> lists them as <c>{revision} {hash}</c> lines, oldest first, like a git reflog. A publish
/// appends one line and flushes it to disk; a torn last line after a crash is ignored. Thread-safe.
/// </summary>
public sealed class CatalogStore
{
    private const string LogName = "revisions";

    private readonly Lock _lock = new();
    private readonly IBlobStore _blobs;
    private readonly string _log;
    private readonly Dictionary<u64, BlobHash> _hashes = [];
    private readonly Dictionary<u64, AssetCatalog> _loaded = [];

    public CatalogStore(IBlobStore blobs, string folder)
    {
        _blobs = blobs;
        Folder = Path.GetFullPath(folder);
        Directory.CreateDirectory(Folder);
        _log = Path.Combine(Folder, LogName);
        if (!File.Exists(_log)) return;

        foreach (var line in File.ReadLines(_log))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && u64.TryParse(parts[0], CultureInfo.InvariantCulture, out var revision)
                                  && BlobHash.TryParse(parts[1], out var hash)
                                  && revision == LatestRevision + 1)
            {
                _hashes[revision] = hash;
                LatestRevision = revision;
            }
        }
    }

    public string Folder { get; }

    /// <summary>0 while nothing has been published.</summary>
    public u64 LatestRevision { get; private set; }

    public AssetCatalog? Latest => LatestRevision == 0 ? null : Get(LatestRevision);

    /// <summary>The catalog of <paramref name="revision"/>, or null if there is no such revision.</summary>
    /// <exception cref="InvalidDataException">The log names a catalog blob that is missing or corrupt.</exception>
    public AssetCatalog? Get(u64 revision)
    {
        lock (_lock)
        {
            if (_loaded.TryGetValue(revision, out var cached)) return cached;
            if (!_hashes.TryGetValue(revision, out var hash)) return null;

            using var stream = _blobs.OpenRead(hash)
                ?? throw new InvalidDataException($"Catalog {revision} is blob {hash}, which the store does not have.");
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            var catalog = MemoryPackSerializer.Deserialize<AssetCatalog>(copy.GetBuffer().AsSpan(0, (i32)copy.Length))
                ?? throw new InvalidDataException($"Catalog blob {hash} is empty.");
            if (catalog.Revision != revision)
                throw new InvalidDataException($"Catalog blob {hash} holds revision {catalog.Revision}, not {revision}.");
            return _loaded[revision] = catalog;
        }
    }

    /// <summary>Stores <paramref name="catalog"/>, which must be the revision after <see cref="LatestRevision"/>.</summary>
    public BlobHash Publish(AssetCatalog catalog)
    {
        lock (_lock)
        {
            if (catalog.Revision != LatestRevision + 1)
                throw new InvalidOperationException(
                    $"Revision {catalog.Revision} can't follow {LatestRevision}; publish {LatestRevision + 1}.");

            var bytes = MemoryPackSerializer.Serialize(catalog);
            var hash = BlobHash.Compute(bytes);
            using (var writer = _blobs.OpenWrite(hash))
            {
                writer.Write(bytes);
                writer.Commit();
            }

            using (var log = new FileStream(_log, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                log.Write(System.Text.Encoding.ASCII.GetBytes(FormattableString.Invariant($"{catalog.Revision} {hash}\n")));
                log.Flush(flushToDisk: true);
            }

            _hashes[catalog.Revision] = hash;
            _loaded[catalog.Revision] = catalog;
            LatestRevision = catalog.Revision;
            return hash;
        }
    }
}
