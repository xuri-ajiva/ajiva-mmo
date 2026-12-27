using System.Buffers;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Networking.Rpc;

namespace Engine.Server.Core.Assets;

/// <summary>
/// One connection's state on the <see cref="AssetServer"/>: its download queue and credit, and the publish it has in
/// progress. Serves <see cref="IAssetCatalog"/>, <see cref="IAssetTransfer"/> and <see cref="IAssetPublish"/>, whose
/// calls arrive on different threads, so all state is under one lock. Sends happen under the lock too; they never
/// block, and the per-system ordering is what keeps pieces of one blob in order.
/// </summary>
public sealed class AssetServerSession : IAssetCatalog, IAssetTransfer, IAssetPublish, IDisposable
{
    private readonly AssetServer _server;
    private readonly IAssetCatalogClient _catalogClient;
    private readonly IAssetTransferClient _transferClient;
    private readonly IAssetPublishClient? _publishClient;
    private readonly Lock _lock = new();

    // Downloads: blobs wanted in order, the one being sent, and how many bytes the client still accepts.
    private readonly List<BlobHash> _wanted = [];
    private BlobHash? _sending;
    private Stream? _sendStream;
    private u64 _sendOffset;
    private u64 _credit;

    private PendingPublish? _publish;

    // Blobs of a rejected publish whose pieces may still be in flight. They arrive before the next Publish call,
    // which is on the same ordered system, so that call clears the set.
    private readonly HashSet<BlobHash> _discarding = [];
    private bool _disposed;

    internal AssetServerSession(AssetServer server, IRpcContext connection, bool canPublish)
    {
        _server = server;
        _catalogClient = connection.GetProxy<IAssetCatalogClient>();
        _transferClient = connection.GetProxy<IAssetTransferClient>();
        if (canPublish) _publishClient = connection.GetProxy<IAssetPublishClient>();
    }

    public void ResolveClosure(u32 requestId, AssetId root, u64 revision, AssetChannels channels)
    {
        var catalogs = _server.Catalogs;
        var catalog = revision == 0 ? catalogs.Latest : catalogs.Get(revision);
        if (catalog is null)
        {
            _catalogClient.Failed(requestId,
                revision == 0 ? "Nothing has been published yet." : $"Revision {revision} does not exist.");
            return;
        }

        if (!catalog.TryGet(root, out _))
        {
            _catalogClient.Failed(requestId, $"Asset {root} is not in revision {catalog.Revision}.");
            return;
        }

        _catalogClient.Closure(requestId, catalog.ResolveClosure(root, channels));
    }

    public void ListAssets(u32 requestId, u64 revision, AssetType type)
    {
        var catalogs = _server.Catalogs;
        var catalog = revision == 0 ? catalogs.Latest : catalogs.Get(revision);
        if (catalog is null && revision == 0)
        {
            // An empty store is revision 0 without assets, which is also what the first publish is based on.
            _catalogClient.Assets(requestId, 0, []);
            return;
        }

        if (catalog is null)
        {
            _catalogClient.Failed(requestId, $"Revision {revision} does not exist.");
            return;
        }

        _catalogClient.Assets(requestId, catalog.Revision, [
            .. catalog.Entries
                .Where(entry => type == AssetType.None || entry.Type == type)
                .Select(entry => new AssetSummary(entry.Id, entry.Type, entry.Name)),
        ]);
    }

    public void FollowRevisions(bool follow) => _server.Follow(this, follow);

    internal void NotifyRevision(u64 revision, ReadOnlySpan<AssetId> changed)
    {
        try
        {
            _catalogClient.RevisionPublished(revision, changed);
        }
        catch (RpcConnectionClosedException)
        {
            // The connection is going away; Dispose unfollows.
        }
    }

    /// <summary>Suggests blobs for the client to preload.</summary>
    public void Offer(ReadOnlySpan<BlobHash> blobs) => _catalogClient.Offer(blobs);

    #region Transfer

    public void Want(ReadOnlySpan<BlobHash> blobs)
    {
        lock (_lock)
        {
            foreach (var blob in blobs)
            {
                if (blob != _sending && !_wanted.Contains(blob))
                    _wanted.Add(blob);
            }

            Pump();
        }
    }

    public void Cancel(ReadOnlySpan<BlobHash> blobs)
    {
        lock (_lock)
        {
            foreach (var blob in blobs)
            {
                _wanted.Remove(blob);
                if (blob == _sending) CloseSending();
            }

            Pump();
        }
    }

    public void Credit(u64 bytes)
    {
        lock (_lock)
        {
            _credit = Math.Min(_credit + bytes, (u64)AssetTransferLimits.MaxOutstandingCredit);
            Pump();
        }
    }

    /// <summary>Sends pieces until the credit or the queue runs out. Called under the lock.</summary>
    private void Pump()
    {
        if (_disposed) return;

        while (true)
        {
            if (_sendStream is null && !OpenNext()) return;

            var total = (u64)_sendStream!.Length;
            var remaining = total - _sendOffset;
            // An empty blob still gets one (empty) piece, so the client sees it complete.
            if (remaining > 0 && _credit == 0) return;

            var length = (i32)Math.Min(Math.Min(remaining, _credit), AssetTransferLimits.PieceBytes);
            var buffer = ArrayPool<u8>.Shared.Rent(Math.Max(length, 1));
            try
            {
                _sendStream.ReadExactly(buffer, 0, length);
                _transferClient.Piece(_sending!.Value, _sendOffset, total, buffer.AsSpan(0, length));
            }
            finally
            {
                ArrayPool<u8>.Shared.Return(buffer);
            }

            _sendOffset += (u64)length;
            _credit -= (u64)length;
            if (_sendOffset == total) CloseSending();
        }
    }

    /// <summary>Opens the next wanted blob the store has; reports the ones it doesn't.</summary>
    private bool OpenNext()
    {
        while (_wanted.Count > 0)
        {
            var next = _wanted[0];
            _wanted.RemoveAt(0);
            var stream = _server.Blobs.OpenRead(next);
            if (stream is null)
            {
                _transferClient.Missing(next);
                continue;
            }

            _sending = next;
            _sendStream = stream;
            _sendOffset = 0;
            return true;
        }

        return false;
    }

    private void CloseSending()
    {
        _sendStream?.Dispose();
        _sendStream = null;
        _sending = null;
        _sendOffset = 0;
    }

    #endregion

    #region Publish

    /// <summary>A publish waiting for its blobs. Writers exist only for blobs whose upload has started.</summary>
    private sealed class PendingPublish(u32 requestId, u64 baseRevision, AssetEntry[] upserts, AssetId[] removals,
        Dictionary<BlobHash, u64> needed)
    {
        public u32 RequestId { get; } = requestId;
        public u64 BaseRevision { get; } = baseRevision;
        public AssetEntry[] Upserts { get; } = upserts;
        public AssetId[] Removals { get; } = removals;

        /// <summary>Blobs still to arrive, with their declared sizes.</summary>
        public Dictionary<BlobHash, u64> Needed { get; } = needed;

        public Dictionary<BlobHash, BlobWriter> Writers { get; } = [];

        public void DisposeWriters()
        {
            foreach (var writer in Writers.Values) writer.Dispose();
            Writers.Clear();
        }
    }

    public void Publish(u32 requestId, u64 baseRevision, AssetEntry[] upserts, ReadOnlySpan<AssetId> removals)
    {
        if (_publishClient is null)
            throw new RpcProtocolException("Publishing needs the Management role.");

        lock (_lock)
        {
            _discarding.Clear();
            if (_publish is not null)
                throw new RpcProtocolException(
                    $"Publish {requestId} arrived while publish {_publish.RequestId} is still in progress.");

            if (baseRevision != _server.Catalogs.LatestRevision)
            {
                _publishClient.Rejected(requestId,
                    $"The publish is based on revision {baseRevision}, but the latest is {_server.Catalogs.LatestRevision}.");
                return;
            }

            Dictionary<BlobHash, u64> needed = [];
            foreach (var blob in upserts.SelectMany(entry => entry.Blobs))
            {
                if (needed.TryGetValue(blob.Hash, out var size) && size != blob.Size)
                {
                    _publishClient.Rejected(requestId, $"Blob {blob.Hash} is declared with sizes {size} and {blob.Size}.");
                    return;
                }

                if (!_server.Blobs.Contains(blob.Hash)) needed[blob.Hash] = blob.Size;
            }

            _publish = new PendingPublish(requestId, baseRevision, upserts, removals.ToArray(), needed);
            if (needed.Count == 0)
            {
                CommitPublish();
                return;
            }

            _publishClient.NeedBlobs(requestId, [.. needed.Keys]);
            _publishClient.Credit((u64)AssetTransferLimits.MaxOutstandingCredit);
        }
    }

    public void Piece(BlobHash blob, u64 offset, u64 totalSize, ReadOnlySpan<u8> data)
    {
        if (_publishClient is null)
            throw new RpcProtocolException("Publishing needs the Management role.");

        lock (_lock)
        {
            if (_discarding.Contains(blob)) return;
            var publish = _publish ?? throw new RpcProtocolException($"Piece of {blob} arrived without a publish.");
            if (!publish.Needed.TryGetValue(blob, out var size))
                throw new RpcProtocolException($"Piece of {blob}, which the server did not ask for.");
            if (totalSize != size)
                throw new RpcProtocolException($"Blob {blob} was declared with {size} bytes, the piece says {totalSize}.");

            if (!publish.Writers.TryGetValue(blob, out var writer))
                publish.Writers[blob] = writer = _server.Blobs.OpenWrite(blob);
            if (offset != writer.Length || offset + (u64)data.Length > size)
                throw new RpcProtocolException(
                    $"Piece of {blob} at {offset}+{data.Length} doesn't continue {writer.Length} of {size} bytes.");

            writer.Write(data);
            if (data.Length > 0) _publishClient.Credit((u64)data.Length);
            if (writer.Length < size) return;

            publish.Writers.Remove(blob);
            publish.Needed.Remove(blob);
            try
            {
                using (writer) writer.Commit();
            }
            catch (InvalidDataException e)
            {
                RejectPublish(e.Message);
                return;
            }

            if (publish.Needed.Count == 0) CommitPublish();
        }
    }

    /// <summary>Turns the pending publish into a revision. Called under the lock with every blob in the store.</summary>
    private void CommitPublish()
    {
        var publish = _publish!;
        _publish = null;
        try
        {
            var catalog = _server.Publish(publish.BaseRevision, publish.Upserts, publish.Removals);
            _publishClient!.Published(publish.RequestId, catalog.Revision);
        }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException)
        {
            _server.Logger.LogWarning("Publish {RequestId} rejected: {Reason}", publish.RequestId, e.Message);
            _publishClient!.Rejected(publish.RequestId, e.Message);
        }
    }

    private void RejectPublish(string reason)
    {
        var publish = _publish!;
        _publish = null;
        publish.DisposeWriters();
        _discarding.UnionWith(publish.Needed.Keys);
        _server.Logger.LogWarning("Publish {RequestId} rejected: {Reason}", publish.RequestId, reason);
        _publishClient!.Rejected(publish.RequestId, reason);
    }

    #endregion

    public void Dispose()
    {
        _server.Follow(this, false);
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            CloseSending();
            _wanted.Clear();
            _publish?.DisposeWriters();
            _publish = null;
        }
    }
}
