using System.Globalization;
using Common.Assets;
using MemoryPack;

namespace Server.Common.Assets;

/// <summary>
/// The latest catalog of a blob store. Catalogs are stored as blobs themselves; a small head file names the newest
/// one as <c>{revision} {hash}</c>, like a git ref. The head is replaced atomically (temp file, then rename).
/// </summary>
public static class CatalogHead
{
    public static AssetCatalog? Load(IBlobStore store, string headFile)
    {
        if (!File.Exists(headFile)) return null;
        var parts = File.ReadAllText(headFile).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !u64.TryParse(parts[0], CultureInfo.InvariantCulture, out var revision)
                              || !BlobHash.TryParse(parts[1], out var hash))
            throw new InvalidDataException($"{headFile} is not '<revision> <hash>'.");

        using var stream = store.OpenRead(hash)
            ?? throw new InvalidDataException($"{headFile} names catalog blob {hash}, which the store does not have.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        var catalog = MemoryPackSerializer.Deserialize<AssetCatalog>(copy.GetBuffer().AsSpan(0, (i32)copy.Length))
            ?? throw new InvalidDataException($"Catalog blob {hash} is empty.");
        if (catalog.Revision != revision)
            throw new InvalidDataException($"{headFile} says revision {revision}, the catalog blob is {catalog.Revision}.");
        return catalog;
    }

    public static BlobHash Save(IBlobStore store, string headFile, AssetCatalog catalog)
    {
        var bytes = MemoryPackSerializer.Serialize(catalog);
        var hash = BlobHash.Compute(bytes);
        using (var writer = store.OpenWrite(hash))
        {
            writer.Write(bytes);
            writer.Commit();
        }

        var temp = headFile + ".tmp";
        File.WriteAllText(temp, FormattableString.Invariant($"{catalog.Revision} {hash}\n"));
        File.Move(temp, headFile, overwrite: true);
        return hash;
    }
}
