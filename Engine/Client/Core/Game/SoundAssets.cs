using Engine.Client.Audio;
using Engine.Common.Core.Assets;
using Engine.Interception;

namespace Engine.Client.Core.Game;

/// <summary>
/// The sounds of the asset catalog, for <see cref="IAudio"/>. Each is loaded when it is first asked for and stays. A new
/// revision replaces it: loops that are playing go on with the old one. Thread-safe.
/// </summary>
[ExcludeFromInterception]
public sealed class SoundAssets : IAssetRevisionListener, IDisposable
{
    private readonly IAssetSource? _assets;
    private readonly ILogger<SoundAssets> _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<AssetId, Slot> _slots = [];
    private readonly CancellationTokenSource _disposed = new();

    private sealed class Slot
    {
        public Sound? Sound;
        public BlobHash Blob;
        public bool IsLoading;

        /// <summary>Something changed while it was loading.</summary>
        public bool IsOutdated;
    }

    /// <param name="assets">Null for a program without assets: then there are no sounds.</param>
    public SoundAssets(ILogger<SoundAssets> logger, IAssetSource? assets = null)
    {
        _assets = assets;
        _logger = logger;
        assets?.Follow(this);
    }

    /// <summary>
    /// The sound, or null until it is loaded, which this starts. A sound that is needed at once, such as a shot, has to
    /// be asked for earlier (<see cref="Preload"/>), or its first time is silent.
    /// </summary>
    public Sound? Get(AssetId id)
    {
        if (_assets is null) return null;
        lock (_lock)
        {
            if (_slots.TryGetValue(id, out var slot)) return slot.Sound;
            _slots.Add(id, slot = new Slot());
            StartLoading(_assets, id, slot);
            return null;
        }
    }

    public void Preload(params ReadOnlySpan<AssetId> ids)
    {
        foreach (var id in ids) Get(id);
    }

    void IAssetRevisionListener.OnRevision(u64 revision, IReadOnlySet<AssetId>? changed)
    {
        lock (_lock)
        {
            foreach (var (id, slot) in _slots)
            {
                if (changed is not null && !changed.Contains(id)) continue;
                if (slot.IsLoading) slot.IsOutdated = true;
                else StartLoading(_assets!, id, slot);
            }
        }
    }

    /// <summary>Called under the lock.</summary>
    private void StartLoading(IAssetSource assets, AssetId id, Slot slot)
    {
        if (_disposed.IsCancellationRequested) return;
        slot.IsLoading = true;
        slot.IsOutdated = false;
        var known = slot.Blob;
        _ = Task.Run(() => LoadAsync(assets, id, slot, known, _disposed.Token), CancellationToken.None);
    }

    private async Task LoadAsync(IAssetSource assets, AssetId id, Slot slot, BlobHash known, CancellationToken token)
    {
        (Sound Sound, BlobHash Blob)? loaded = null;
        try
        {
            var closure = await assets.LoadAsync(id, 0, AssetChannels.Audio, token: token);
            var entry = closure.Assets.First(asset => asset.Id == id);
            if (entry is not { Type: AssetType.Sound, Blobs: [var blob] })
                throw new InvalidDataException($"{entry.Name} is a {entry.Type} with {entry.Blobs.Count} blobs for sound.");
            // The mixer keeps every sound it has played, so one that didn't change must stay the same object.
            if (blob.Hash != known) loaded = (Decode(entry.Name, BlobContent.Read(assets.Blobs, blob)), blob.Hash);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Loading sound {Sound} failed", id);
        }

        lock (_lock)
        {
            slot.IsLoading = false;
            if (loaded is { } result) (slot.Sound, slot.Blob) = result;
            if (slot.IsOutdated) StartLoading(assets, id, slot);
        }
    }

    private static Sound Decode(string name, ReadOnlySpan<u8> blob)
    {
        var header = SoundBlobHeader.Read(blob);
        return new Sound(name, (i32)header.SampleRate, header.Samples(blob, 0),
            header.Channels == 2 ? header.Samples(blob, 1) : null, new SoundRange(header.Near, header.Far));
    }

    public void Dispose()
    {
        _assets?.Unfollow(this);
        lock (_lock) _disposed.Cancel();
    }
}
