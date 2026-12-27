using MemoryPack;

namespace Engine.Common.Core.Assets;

/// <summary>
/// What an asset client keeps locally: the blobs, and the last closure resolved for each (root, channels), so a level
/// whose blobs are all cached loads while the asset server is offline. Closures are stored as blobs; with a folder,
/// <c>closures/{root}-{channels}</c> holds the hash of the latest one, rewritten only when it changes. Without a
/// folder, the pointers live in memory (pair with a <see cref="MemoryBlobStore"/> for a client that writes nothing).
/// Thread-safe.
/// </summary>
public sealed class AssetCache
{
    private readonly Lock _lock = new();
    private readonly string? _closureFolder;
    private readonly Dictionary<(AssetId, AssetChannels), AssetClosure> _closures = [];

    public AssetCache(IBlobStore blobs, string? folder)
    {
        Blobs = blobs;
        if (folder is null) return;
        _closureFolder = Path.Combine(Path.GetFullPath(folder), "closures");
        Directory.CreateDirectory(_closureFolder);
    }

    public IBlobStore Blobs { get; }

    /// <summary>Whether what it adds takes up memory rather than disk space.</summary>
    public bool IsInMemory => _closureFolder is null;

    /// <summary>A cache that lives only in memory.</summary>
    public static AssetCache InMemory() => new(new MemoryBlobStore(), null);

    /// <summary>The last closure remembered for <paramref name="root"/> and <paramref name="channels"/>, or null.</summary>
    public AssetClosure? LastClosure(AssetId root, AssetChannels channels)
    {
        lock (_lock)
        {
            if (_closures.TryGetValue((root, channels), out var known)) return known;
            if (_closureFolder is null) return null;

            var pointer = PointerPath(root, channels);
            if (!File.Exists(pointer) || !BlobHash.TryParse(File.ReadAllText(pointer).Trim(), out var hash)) return null;

            using var stream = Blobs.OpenRead(hash);
            if (stream is null) return null;
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            var closure = MemoryPackSerializer.Deserialize<AssetClosure>(copy.GetBuffer().AsSpan(0, (i32)copy.Length));
            if (closure is null) return null;
            return _closures[(root, channels)] = closure;
        }
    }

    /// <summary>Makes <paramref name="closure"/> the last one for its root and channels.</summary>
    public void Remember(AssetClosure closure)
    {
        lock (_lock)
        {
            var key = (closure.Root, closure.Channels);
            if (_closures.TryGetValue(key, out var known) && known.Revision == closure.Revision) return;
            _closures[key] = closure;
            if (_closureFolder is null) return;

            var bytes = MemoryPackSerializer.Serialize(closure);
            var hash = BlobHash.Compute(bytes);
            if (!Blobs.Contains(hash))
            {
                using var writer = Blobs.OpenWrite(hash);
                writer.Write(bytes);
                writer.Commit();
            }

            var pointer = PointerPath(closure.Root, closure.Channels);
            var text = hash.ToString();
            if (File.Exists(pointer) && File.ReadAllText(pointer).Trim() == text) return;
            // A torn pointer reads as "no closure", which only costs a round trip, so no temp file and rename.
            File.WriteAllText(pointer, text);
        }
    }

    private string PointerPath(AssetId root, AssetChannels channels) =>
        Path.Combine(_closureFolder!, $"{root}-{(u32)channels:x}");
}
