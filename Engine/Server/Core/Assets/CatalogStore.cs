using System.Globalization;
using Engine.Common.Core.Assets;
using MemoryPack;

namespace Engine.Server.Core.Assets;

/// <summary>
/// The catalog revisions of a blob store. Catalogs are stored as blobs themselves; the file <c>revisions</c> in
/// <see cref="Folder"/> lists them as <c>{revision} {hash}</c> lines, oldest first, like a git reflog. A publish
/// appends one line and flushes it to disk; a torn last line after a crash is ignored. The oldest may be gone, see
/// <see cref="StoreCleanup"/>. Thread-safe.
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
                                  && (LatestRevision == 0 || revision == LatestRevision + 1))
            {
                if (LatestRevision == 0) FirstRevision = revision;
                _hashes[revision] = hash;
                LatestRevision = revision;
            }
        }
    }

    /// <summary>What a catalog's blob starts with. Changes with the members of <see cref="AssetCatalog"/>.</summary>
    private static ReadOnlySpan<u8> Format => "ACAT2"u8;

    public string Folder { get; }

    /// <summary>The oldest that is still there; 1 while nothing has been published.</summary>
    public u64 FirstRevision { get; private set; } = 1;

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
            var bytes = copy.GetBuffer().AsSpan(0, (i32)copy.Length);
            if (!bytes.StartsWith(Format))
                throw new InvalidDataException($"{Folder} was cooked by another version of the cooker. Cook everything into an empty folder.");
            var catalog = MemoryPackSerializer.Deserialize<AssetCatalog>(bytes[Format.Length..])
                ?? throw new InvalidDataException($"Catalog blob {hash} is empty.");
            if (catalog.Revision != revision)
                throw new InvalidDataException($"Catalog blob {hash} holds revision {catalog.Revision}, not {revision}.");
            return _loaded[revision] = catalog;
        }
    }

    /// <summary>The blob that holds the catalog of <paramref name="revision"/>, which must exist.</summary>
    public BlobHash HashOf(u64 revision)
    {
        lock (_lock) return _hashes[revision];
    }

    /// <summary>Drops the revisions before <paramref name="first"/> from the list. Their blobs stay.</summary>
    internal void ForgetBefore(u64 first)
    {
        lock (_lock)
        {
            var temp = _log + ".new";
            File.WriteAllLines(temp, _hashes.Where(entry => entry.Key >= first).OrderBy(entry => entry.Key)
                .Select(entry => FormattableString.Invariant($"{entry.Key} {entry.Value}")));
            File.Move(temp, _log, overwrite: true);
            for (; FirstRevision < first; FirstRevision++)
            {
                _hashes.Remove(FirstRevision);
                _loaded.Remove(FirstRevision);
            }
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

            u8[] bytes = [.. Format, .. MemoryPackSerializer.Serialize(catalog)];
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
