using Engine.Common.Core.Networking.Rpc;
using Engine.Interception;
using Microsoft.Extensions.Logging;

namespace Engine.Common.Core.Assets;

/// <summary>An asset or blob could not be loaded: unknown to the server, missing from its store, or corrupt.</summary>
public sealed class AssetLoadException(string message) : Exception(message);

/// <summary>The answer to <see cref="AssetClient.ListAsync"/>.</summary>
public sealed record AssetListing(u64 Revision, IReadOnlyList<AssetSummary> Assets);

/// <summary>A snapshot of an <see cref="AssetClient"/> for tools.</summary>
public readonly record struct AssetClientStats(
    bool Connected, i32 PendingClosures, i32 QueuedBlobs, u64 BlobsReceived, u64 BytesReceived, i64 OutstandingCredit);

/// <summary>A blob being downloaded; <see cref="Size"/> is 0 until its first piece arrives.</summary>
public readonly record struct AssetDownloadInfo(BlobHash Blob, u64 Received, u64 Size);

/// <summary>
/// The consumer side of the asset server, shared by game clients and (later) workers: resolves closures, downloads the
/// blobs the <see cref="AssetCache"/> lacks, and keeps the server's credit topped up. Independent of how the
/// connection is made: the host calls <see cref="Attach"/> once, then <see cref="OnConnected"/> and
/// <see cref="OnDisconnected"/> as the connection comes and goes. Requests made while disconnected wait for the next
/// connection, except closures the cache can answer. Callbacks arrive on network threads; all state is under one lock,
/// including writing pieces to the cache, so a piece write briefly blocks callers.
/// </summary>
[ExcludeFromInterception]
public sealed class AssetClient(AssetCache cache, ILogger<AssetClient> logger)
    : IAssetSource, IAssetCatalogClient, IAssetTransferClient
{
    /// <summary>Credit is topped up to the maximum once less than half of it is left, so small blobs don't each cost a message.</summary>
    private const i64 CreditRefillBelow = AssetTransferLimits.MaxOutstandingCredit / 2;

    private readonly Lock _lock = new();
    private IAssetCatalog? _catalog;
    private IAssetTransfer? _transfer;
    private bool _connected;
    private u64 _latestRevision;

    // Replaced as a whole under the lock, so a notification can walk it without holding the lock.
    private IAssetRevisionListener[] _followers = [];

    private readonly Dictionary<u32, PendingClosure> _closures = [];
    private readonly Dictionary<u32, PendingList> _lists = [];
    private u32 _nextRequest;

    // Blobs wanted, in the order they were asked for; that order is re-sent after a reconnect.
    private readonly OrderedDictionary<BlobHash, Download> _downloads = [];
    private i64 _outstandingCredit;
    private u64 _blobsReceived;
    private u64 _bytesReceived;

    public AssetCache Cache { get; } = cache;

    public IBlobStore Blobs => Cache.Blobs;

    /// <summary>The newest revision heard of, 0 before the first. It is only current while someone follows.</summary>
    public u64 LatestRevision
    {
        get
        {
            lock (_lock) return _latestRevision;
        }
    }

    public AssetClientStats Stats
    {
        get
        {
            lock (_lock)
                return new AssetClientStats(_connected, _closures.Count, _downloads.Count, _blobsReceived,
                    _bytesReceived, _outstandingCredit);
        }
    }

    /// <summary>The first <paramref name="max"/> downloads in the order they were wanted.</summary>
    public AssetDownloadInfo[] Downloads(i32 max)
    {
        lock (_lock)
        {
            var result = new AssetDownloadInfo[Math.Min(max, _downloads.Count)];
            for (var i = 0; i < result.Length; i++)
            {
                var (blob, download) = _downloads.GetAt(i);
                result[i] = new AssetDownloadInfo(blob, download.Writer?.Length ?? 0, download.Size);
            }

            return result;
        }
    }

    private sealed class PendingClosure(AssetId root, u64 revision, AssetChannels channels)
    {
        public AssetId Root { get; } = root;
        public u64 Revision { get; } = revision;
        public AssetChannels Channels { get; } = channels;
        public TaskCompletionSource<AssetClosure> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class PendingList(u64 revision, AssetType type)
    {
        public u64 Revision { get; } = revision;
        public AssetType Type { get; } = type;
        public TaskCompletionSource<AssetListing> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Download
    {
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The blob being received on the current connection; null until its first piece.</summary>
        public BlobWriter? Writer { get; set; }

        public u64 Size { get; set; }
    }

    #region Connection

    /// <summary>Where requests go. The proxies must stay valid across reconnects (as <c>LinkClient</c>'s do).</summary>
    public void Attach(IRpcContext connection)
    {
        lock (_lock)
        {
            _catalog = connection.GetProxy<IAssetCatalog>();
            _transfer = connection.GetProxy<IAssetTransfer>();
        }
    }

    /// <summary>
    /// Re-sends everything still pending: closure requests, the revision subscription, wants and credit. Followers are
    /// told that anything may have changed, since revisions published while disconnected were missed.
    /// </summary>
    public void OnConnected()
    {
        IAssetRevisionListener[] followers;
        lock (_lock)
        {
            if (_catalog is null || _transfer is null)
                throw new InvalidOperationException($"{nameof(Attach)} a connection before it connects.");

            _connected = true;
            _outstandingCredit = 0;
            foreach (var (id, pending) in _closures)
                Send(() => _catalog.ResolveClosure(id, pending.Root, pending.Revision, pending.Channels));
            foreach (var (id, pending) in _lists)
                Send(() => _catalog.ListAssets(id, pending.Revision, pending.Type));
            if (_followers.Length > 0) Send(() => _catalog.FollowRevisions(true));
            if (_downloads.Count > 0)
            {
                BlobHash[] wanted = [.. _downloads.Keys];
                Send(() => _transfer.Want(wanted));
                TopUpCredit();
            }

            followers = _followers;
        }

        foreach (var follower in followers) follower.OnRevision(0, null);
    }

    /// <summary>Drops partially received blobs; they are asked for again from the start on the next connection.</summary>
    public void OnDisconnected()
    {
        lock (_lock)
        {
            _connected = false;
            foreach (var download in _downloads.Values)
            {
                download.Writer?.Dispose();
                download.Writer = null;
            }
        }
    }

    /// <summary>Calls the server; a connection closing underneath is fine, <see cref="OnConnected"/> re-sends.</summary>
    private void Send(Action call)
    {
        if (!_connected) return;
        try
        {
            call();
        }
        catch (RpcConnectionClosedException)
        {
        }
    }

    #endregion

    #region Requests

    /// <summary>
    /// The closure of <paramref name="root"/> at <paramref name="revision"/> (0 = latest). While disconnected, the last
    /// cached closure answers if it fits the revision; otherwise the request waits for a connection.
    /// </summary>
    /// <exception cref="AssetLoadException">The server doesn't know the root or the revision.</exception>
    public Task<AssetClosure> ResolveAsync(AssetId root, u64 revision, AssetChannels channels,
        CancellationToken token = default)
    {
        lock (_lock)
        {
            if (!_connected && Cache.LastClosure(root, channels) is { } cached
                            && (revision == 0 || cached.Revision == revision))
                return Task.FromResult(cached);

            var id = ++_nextRequest;
            var pending = new PendingClosure(root, revision, channels);
            _closures[id] = pending;
            Send(() => _catalog!.ResolveClosure(id, root, revision, channels));
            return pending.Result.Task.WaitAsync(token);
        }
    }

    /// <summary>
    /// The catalog's assets of <paramref name="type"/> (<see cref="AssetType.None"/> for all) at
    /// <paramref name="revision"/> (0 = latest). Not cached: while disconnected the request waits for a connection.
    /// </summary>
    /// <exception cref="AssetLoadException">The server doesn't know the revision.</exception>
    public Task<AssetListing> ListAsync(AssetType type, u64 revision = 0, CancellationToken token = default)
    {
        lock (_lock)
        {
            var id = ++_nextRequest;
            var pending = new PendingList(revision, type);
            _lists[id] = pending;
            Send(() => _catalog!.ListAssets(id, revision, type));
            return pending.Result.Task.WaitAsync(token);
        }
    }

    /// <summary>Completes once every blob is in the cache. Downloads are shared and continue if the token cancels.</summary>
    /// <exception cref="AssetLoadException">A blob is missing on the server or arrived corrupt.</exception>
    public Task FetchAsync(IEnumerable<BlobHash> blobs, CancellationToken token = default)
    {
        List<Task> waits = [];
        lock (_lock)
        {
            List<BlobHash> wanted = [];
            foreach (var blob in blobs)
            {
                if (_downloads.TryGetValue(blob, out var running))
                {
                    waits.Add(running.Done.Task);
                    continue;
                }

                if (Cache.Blobs.Contains(blob)) continue;
                var download = new Download();
                _downloads.Add(blob, download);
                waits.Add(download.Done.Task);
                wanted.Add(blob);
            }

            if (wanted.Count > 0)
            {
                Send(() => _transfer!.Want([.. wanted]));
                TopUpCredit();
            }
        }

        return Task.WhenAll(waits).WaitAsync(token);
    }

    public void Release(BlobHash blob)
    {
        if (Cache.IsInMemory) Cache.Blobs.Delete(blob);
    }

    /// <summary>
    /// Resolves the closure and fetches its blobs that <paramref name="select"/> accepts (all by default, for example
    /// to skip mesh variants for other vertex layouts).
    /// </summary>
    public async Task<AssetClosure> LoadAsync(AssetId root, u64 revision, AssetChannels channels,
        Func<AssetBlob, bool>? select = null, CancellationToken token = default)
    {
        var closure = await ResolveAsync(root, revision, channels, token);
        var blobs = closure.Blobs;
        if (select is not null) blobs = blobs.Where(select);
        await FetchAsync(blobs.Select(blob => blob.Hash), token);
        return closure;
    }

    public void Follow(IAssetRevisionListener listener)
    {
        lock (_lock)
        {
            _followers = [.. _followers, listener];
            if (_followers.Length == 1) Send(() => _catalog!.FollowRevisions(true));
        }
    }

    public void Unfollow(IAssetRevisionListener listener)
    {
        lock (_lock)
        {
            if (!_followers.Contains(listener)) return;
            _followers = [.. _followers.Where(follower => follower != listener)];
            if (_followers.Length == 0) Send(() => _catalog!.FollowRevisions(false));
        }
    }

    /// <summary>Grants credit back up to the maximum once it runs low, while anything is wanted. Under the lock.</summary>
    private void TopUpCredit()
    {
        if (!_connected || _downloads.Count == 0 || _outstandingCredit >= CreditRefillBelow) return;
        var grant = AssetTransferLimits.MaxOutstandingCredit - _outstandingCredit;
        _outstandingCredit = AssetTransferLimits.MaxOutstandingCredit;
        Send(() => _transfer!.Credit((u64)grant));
    }

    #endregion

    #region Callbacks

    void IAssetCatalogClient.Closure(u32 requestId, AssetClosure closure)
    {
        PendingClosure? pending;
        lock (_lock)
        {
            if (!_closures.Remove(requestId, out pending)) return;
            _latestRevision = Math.Max(_latestRevision, closure.Revision);
        }

        Cache.Remember(closure);
        pending.Result.TrySetResult(closure);
    }

    void IAssetCatalogClient.Assets(u32 requestId, u64 revision, AssetSummary[] assets)
    {
        PendingList? pending;
        lock (_lock)
        {
            if (!_lists.Remove(requestId, out pending)) return;
            _latestRevision = Math.Max(_latestRevision, revision);
        }

        pending.Result.TrySetResult(new AssetListing(revision, assets));
    }

    void IAssetCatalogClient.Failed(u32 requestId, string reason)
    {
        PendingClosure? closure;
        PendingList? list;
        lock (_lock)
        {
            _closures.Remove(requestId, out closure);
            _lists.Remove(requestId, out list);
        }

        closure?.Result.TrySetException(new AssetLoadException(reason));
        list?.Result.TrySetException(new AssetLoadException(reason));
    }

    void IAssetCatalogClient.RevisionPublished(u64 revision, ReadOnlySpan<AssetId> changed)
    {
        IAssetRevisionListener[] followers;
        lock (_lock)
        {
            _latestRevision = Math.Max(_latestRevision, revision);
            followers = _followers;
        }

        HashSet<AssetId> ids = [.. changed];
        foreach (var follower in followers) follower.OnRevision(revision, ids);
    }

    /// <summary>Fetches what the server suggests and the cache lacks; nobody waits on these.</summary>
    void IAssetCatalogClient.Offer(ReadOnlySpan<BlobHash> blobs) => _ = FetchAsync(blobs.ToArray());

    void IAssetTransferClient.Piece(BlobHash blob, u64 offset, u64 totalSize, ReadOnlySpan<u8> data)
    {
        lock (_lock)
        {
            _outstandingCredit -= data.Length;
            _bytesReceived += (u64)data.Length;
            // A blob dropped by a reconnect or already failed: its remaining pieces only return credit.
            if (!_downloads.TryGetValue(blob, out var download))
            {
                TopUpCredit();
                return;
            }

            var writer = download.Writer ??= Cache.Blobs.OpenWrite(blob, totalSize);
            download.Size = totalSize;
            if (offset != writer.Length || offset + (u64)data.Length > totalSize)
                throw new RpcProtocolException(
                    $"Piece of {blob} at {offset}+{data.Length} doesn't continue {writer.Length} of {totalSize} bytes.");

            writer.Write(data);
            if (writer.Length == totalSize)
            {
                _downloads.Remove(blob);
                try
                {
                    using (writer) writer.Commit();
                    _blobsReceived++;
                    download.Done.TrySetResult();
                }
                catch (InvalidDataException e)
                {
                    logger.LogError("Blob {Blob} arrived corrupt: {Reason}", blob, e.Message);
                    Fail(download, e.Message);
                }
            }

            TopUpCredit();
        }
    }

    void IAssetTransferClient.Missing(BlobHash blob)
    {
        lock (_lock)
        {
            if (!_downloads.Remove(blob, out var download)) return;
            logger.LogWarning("Blob {Blob} is not on the asset server", blob);
            Fail(download, $"Blob {blob} is not on the asset server.");
        }
    }

    private static void Fail(Download download, string reason)
    {
        download.Writer?.Dispose();
        download.Writer = null;
        download.Done.TrySetException(new AssetLoadException(reason));
        // Mark the failure observed: offered blobs have no waiter, and awaiters still get the exception.
        _ = download.Done.Task.Exception;
    }

    #endregion
}
