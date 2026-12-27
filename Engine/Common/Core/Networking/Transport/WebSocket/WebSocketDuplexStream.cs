using System.Net;
using System.Net.WebSockets;
using Engine.Common.Core.Networking.Link.Mux;
using Engine.Common.Core.Networking.Rpc;
using Engine.Interception;

namespace Engine.Common.Core.Networking.Transport.WebSocket;

/// <summary>
/// Adapts a <see cref="System.Net.WebSockets.WebSocket"/> (client or server) into the byte stream
/// <see cref="LinkMuxConnection"/> expects. Link's mux framing is self-delimited, so each write emits one binary
/// WebSocket message and reads return bytes as they arrive regardless of message boundaries.
/// </summary>
[ExcludeFromInterception]
public sealed class WebSocketDuplexStream : LinkDuplexStream
{
    private readonly System.Net.WebSockets.WebSocket _socket;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly WebSocketByteStream _stream;
    private i32 _disposed;

    public WebSocketDuplexStream(
        System.Net.WebSockets.WebSocket socket,
        IPEndPoint? localEndPoint = null,
        IPEndPoint? remoteEndPoint = null)
    {
        _socket = socket;
        LocalEndPoint = localEndPoint;
        RemoteEndPoint = remoteEndPoint;
        _stream = new WebSocketByteStream(socket, _disposeCts.Token);
    }

    public override Stream Stream => _stream;
    public override IPEndPoint? LocalEndPoint { get; }
    public override IPEndPoint? RemoteEndPoint { get; }

    public override async ValueTask ShutdownSendAsync()
    {
        if (_socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
            return;

        try
        {
            await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, _disposeCts.Token);
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            // Peer already closed, aborted, or we are disposing.
        }
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await _disposeCts.CancelAsync();

        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived or WebSocketState.CloseSent)
                _socket.Abort();
        }
        catch (ObjectDisposedException)
        {
        }

        _socket.Dispose();
        _disposeCts.Dispose();
    }

    [ExcludeFromInterception]
    private sealed class WebSocketByteStream(System.Net.WebSockets.WebSocket socket, CancellationToken disposeToken) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override i64 Length => throw new NotSupportedException();

        public override i64 Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<i32> ReadAsync(Memory<u8> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty) return 0;

            using var linked = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(disposeToken, cancellationToken)
                : null;
            var token = linked?.Token ?? disposeToken;

            while (true)
            {
                var result = await socket.ReceiveAsync(buffer, token);
                if (result.MessageType == WebSocketMessageType.Close)
                    return 0;
                if (result.MessageType != WebSocketMessageType.Binary)
                    throw new RpcProtocolException($"Expected a binary WebSocket message, got {result.MessageType}.");
                if (result.Count > 0)
                    return result.Count;
            }
        }

        public override Task<i32> ReadAsync(u8[] buffer, i32 offset, i32 count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<u8> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty) return;

            using var linked = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(disposeToken, cancellationToken)
                : null;
            var token = linked?.Token ?? disposeToken;

            await socket.SendAsync(buffer, WebSocketMessageType.Binary, endOfMessage: true, token);
        }

        public override Task WriteAsync(u8[] buffer, i32 offset, i32 count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override i32 Read(u8[] buffer, i32 offset, i32 count) => throw new NotSupportedException();
        public override void Write(u8[] buffer, i32 offset, i32 count) => throw new NotSupportedException();
        public override i64 Seek(i64 offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(i64 value) => throw new NotSupportedException();
    }
}
