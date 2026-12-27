using System.Buffers;
using Engine.Common.Core.Networking.Rpc;
using Engine.Interception;

namespace Engine.Common.Core.Assets;

/// <summary>The asset server rejected a publish, or the publish couldn't be finished.</summary>
public sealed class AssetPublishException(string message) : Exception(message);

/// <summary>
/// Publishes catalog revisions to an asset server (<see cref="IAssetPublish"/>, which needs the Management role): sends
/// the entries, uploads the blobs the server asks for within the credit it grants, and completes with the new
/// revision. One publish at a time. Server calls arrive in order on one stream, so the uploads are made from them.
/// </summary>
[ExcludeFromInterception]
public sealed class AssetPublisher : IAssetPublishClient
{
    private readonly Lock _lock = new();
    private IAssetPublish? _server;
    private Pending? _pending;
    private u32 _nextRequest;
    private volatile bool _connected;

    private sealed class Pending(u32 requestId, IBlobStore blobs)
    {
        public readonly u32 RequestId = requestId;
        public readonly IBlobStore Blobs = blobs;
        public readonly TaskCompletionSource<u64> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly Queue<BlobHash> Wanted = [];
        public u64 Credit;
        public (BlobHash Hash, Stream Data, u64 Offset)? Sending;
        public u8[]? Buffer;

        public void Close()
        {
            Sending?.Data.Dispose();
            Sending = null;
            if (Buffer is not null) ArrayPool<u8>.Shared.Return(Buffer);
            Buffer = null;
        }
    }

    /// <summary>Whether a publish can be sent now.</summary>
    public bool CanPublish => _connected;

    /// <summary>Sets the connection publishes go over. Before <see cref="OnConnected"/>.</summary>
    public void Attach(IRpcContext connection)
    {
        lock (_lock) _server = connection.GetProxy<IAssetPublish>();
    }

    public void OnConnected() => _connected = true;

    /// <summary>
    /// Publishes <paramref name="upserts"/> and <paramref name="removals"/> on top of <paramref name="baseRevision"/>,
    /// uploading from <paramref name="blobs"/> whatever the server doesn't have yet.
    /// </summary>
    /// <returns>The new revision.</returns>
    /// <exception cref="AssetPublishException">The server rejected it, a blob is missing, or there is no connection.</exception>
    public async Task<u64> PublishAsync(u64 baseRevision, AssetEntry[] upserts, AssetId[] removals, IBlobStore blobs,
        CancellationToken token = default)
    {
        Pending pending;
        IAssetPublish server;
        lock (_lock)
        {
            server = _server ?? throw new InvalidOperationException("Attach the publisher to a connection first.");
            if (!_connected) throw new AssetPublishException("There is no connection to the asset server to publish over.");
            if (_pending is not null) throw new InvalidOperationException("A publish is already in progress.");
            _pending = pending = new Pending(++_nextRequest, blobs);
        }

        try
        {
            server.Publish(pending.RequestId, baseRevision, upserts, removals);
            return await pending.Done.Task.WaitAsync(token);
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_pending, pending)) _pending = null;
                pending.Close();
            }
        }
    }

    /// <summary>Fails the publish in progress: the server forgets it with the connection.</summary>
    public void OnDisconnected()
    {
        _connected = false;
        Fail(null, "The connection to the asset server was lost.");
    }

    void IAssetPublishClient.NeedBlobs(u32 requestId, ReadOnlySpan<BlobHash> blobs)
    {
        lock (_lock)
        {
            if (_pending is not { } pending || pending.RequestId != requestId) return;
            foreach (var blob in blobs) pending.Wanted.Enqueue(blob);
            Upload(pending);
        }
    }

    void IAssetPublishClient.Credit(u64 bytes)
    {
        lock (_lock)
        {
            if (_pending is not { } pending) return;
            pending.Credit += bytes;
            Upload(pending);
        }
    }

    void IAssetPublishClient.Published(u32 requestId, u64 revision)
    {
        lock (_lock)
        {
            if (_pending is { } pending && pending.RequestId == requestId) pending.Done.TrySetResult(revision);
        }
    }

    void IAssetPublishClient.Rejected(u32 requestId, string reason) => Fail(requestId, reason);

    private void Fail(u32? requestId, string reason)
    {
        lock (_lock)
        {
            if (_pending is { } pending && (requestId is null || pending.RequestId == requestId))
                pending.Done.TrySetException(new AssetPublishException(reason));
        }
    }

    /// <summary>Sends pieces while there is credit and something to send. Called under the lock.</summary>
    private void Upload(Pending pending)
    {
        var server = _server!;
        while (!pending.Done.Task.IsCompleted)
        {
            if (pending.Sending is null)
            {
                if (!pending.Wanted.TryDequeue(out var hash)) return;
                if (pending.Blobs.OpenRead(hash) is not { } data)
                {
                    pending.Done.TrySetException(
                        new AssetPublishException($"The server asked for blob {hash}, which the local store doesn't have."));
                    return;
                }

                if (data.Length == 0)
                {
                    data.Dispose();
                    server.Piece(hash, 0, 0, []);
                    continue;
                }

                pending.Sending = (hash, data, 0);
            }

            if (pending.Credit == 0) return;
            var (blob, stream, offset) = pending.Sending.Value;
            var total = (u64)stream.Length;
            pending.Buffer ??= ArrayPool<u8>.Shared.Rent(AssetTransferLimits.PieceBytes);
            var length = (i32)Math.Min(Math.Min(total - offset, pending.Credit), (u64)pending.Buffer.Length);
            stream.ReadExactly(pending.Buffer, 0, length);
            server.Piece(blob, offset, total, pending.Buffer.AsSpan(0, length));
            pending.Credit -= (u64)length;
            offset += (u64)length;
            if (offset < total)
            {
                pending.Sending = (blob, stream, offset);
                continue;
            }

            stream.Dispose();
            pending.Sending = null;
        }
    }
}
