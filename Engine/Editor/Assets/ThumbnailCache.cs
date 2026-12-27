using Engine.Common.Core.Assets;

namespace Engine.Editor.Assets;

/// <summary>
/// Content-addressed, time-sliced thumbnail cache keyed by <see cref="BlobHash"/>.
/// Automatic invalidation: when an asset is republished with new bytes, its <see cref="BlobHash"/> changes and a fresh
/// thumbnail is queued without manual cache clearing. Processes at most <see cref="MaxPerFrame"/> entries per frame so
/// scrolling the Asset Browser never hitches editor FPS.
/// </summary>
public sealed class ThumbnailCache<THandle>(Func<BlobHash, AssetType, THandle> produce, Action<THandle>? release = null,
    i32 maxPerFrame = 2) : IDisposable
{
    private readonly Dictionary<BlobHash, THandle> _ready = [];
    private readonly Queue<(BlobHash Hash, AssetType Type)> _queue = [];
    private readonly HashSet<BlobHash> _queued = [];

    public i32 MaxPerFrame { get; } = Math.Max(1, maxPerFrame);
    public i32 ReadyCount => _ready.Count;
    public i32 PendingCount => _queue.Count;

    /// <summary>
    /// Returns the cached thumbnail for <paramref name="hash"/> if ready, or enqueues it for time-sliced generation and
    /// returns <c>default</c>.
    /// </summary>
    public bool TryGetOrQueue(BlobHash hash, AssetType type, out THandle handle)
    {
        if (hash == default)
        {
            handle = default!;
            return false;
        }

        if (_ready.TryGetValue(hash, out handle!))
            return true;

        if (_queued.Add(hash))
            _queue.Enqueue((hash, type));
        handle = default!;
        return false;
    }

    /// <summary>Generates up to <see cref="MaxPerFrame"/> queued thumbnails. Call once per frame on the render thread.</summary>
    public i32 ProcessFrame()
    {
        var done = 0;
        while (done < MaxPerFrame && _queue.Count > 0)
        {
            var (hash, type) = _queue.Dequeue();
            _queued.Remove(hash);
            if (_ready.ContainsKey(hash)) continue;
            _ready[hash] = produce(hash, type);
            done++;
        }

        return done;
    }

    public void Dispose()
    {
        if (release is not null)
            foreach (var handle in _ready.Values) release(handle);
        _ready.Clear();
        _queue.Clear();
        _queued.Clear();
    }
}
