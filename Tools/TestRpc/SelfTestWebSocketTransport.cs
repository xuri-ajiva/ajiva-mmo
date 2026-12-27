using System.Net;
using System.Net.WebSockets;
using System.Threading.Channels;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Transport.WebSocket;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tools.TestRpc;

/// <summary>
/// <c>ws://</c> for the self-test. Clients dial with <see cref="WebSocketTransport"/>. It leaves listening to
/// ASP.NET Core, so the listener here is Kestrel on loopback, accepting WebSockets the way WebProxy does.
/// </summary>
internal sealed class SelfTestWebSocketTransport : ILinkTransport
{
    private readonly WebSocketTransport _client = new(WebSocketTransport.PlainScheme);

    public string Scheme => WebSocketTransport.PlainScheme;

    public ValueTask<ILinkTransportConnection> ConnectAsync(Uri address, CancellationToken token)
        => _client.ConnectAsync(address, token);

    public async ValueTask<ILinkTransportListener> ListenAsync(IPEndPoint endPoint, CancellationToken token)
    {
        var listener = new Listener();
        try
        {
            await listener.StartAsync(endPoint, token);
            return listener;
        }
        catch
        {
            await listener.DisposeAsync();
            throw;
        }
    }

    private sealed class Listener : ILinkTransportListener
    {
        private readonly Channel<ILinkTransportConnection> _accepted = Channel.CreateUnbounded<ILinkTransportConnection>();
        private readonly CancellationTokenSource _stopping = new();
        private WebApplication? _app;

        public IPEndPoint LocalEndPoint { get; private set; } = null!;

        public async Task StartAsync(IPEndPoint endPoint, CancellationToken token)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(options => options.Listen(endPoint));
            _app = builder.Build();
            _app.UseWebSockets();
            _app.Run(AcceptAsync);
            await _app.StartAsync(token);

            var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
                .Addresses.First();
            LocalEndPoint = new IPEndPoint(endPoint.Address, new Uri(address).Port);
        }

        private async Task AcceptAsync(HttpContext context)
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var subProtocol = context.WebSockets.WebSocketRequestedProtocols
                .FirstOrDefault(p => string.Equals(p, WebSocketTransport.SubProtocol, StringComparison.OrdinalIgnoreCase));
            var socket = new ObservedWebSocket(await context.WebSockets.AcceptWebSocketAsync(subProtocol));
            var connection = WebSocketTransport.Accept(socket, EndPoint(context.Connection.RemoteIpAddress, context.Connection.RemotePort),
                EndPoint(context.Connection.LocalIpAddress, context.Connection.LocalPort));
            if (!_accepted.Writer.TryWrite(connection))
            {
                await connection.DisposeAsync();
                return;
            }

            // Returning would close the socket: hold the request until the Link connection lets go of it.
            await socket.Disposed.WaitAsync(_stopping.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        private static IPEndPoint? EndPoint(IPAddress? address, i32 port) => address is null ? null : new IPEndPoint(address, port);

        public async ValueTask<ILinkTransportConnection> AcceptAsync(CancellationToken token)
        {
            try
            {
                return await _accepted.Reader.ReadAsync(token);
            }
            catch (ChannelClosedException)
            {
                throw new ObjectDisposedException(nameof(SelfTestWebSocketTransport));
            }
        }

        public async ValueTask DisposeAsync()
        {
            _accepted.Writer.TryComplete();
            while (_accepted.Reader.TryRead(out var unclaimed))
                await unclaimed.DisposeAsync();
            await _stopping.CancelAsync();
            if (_app is not null)
            {
                await _app.StopAsync();
                await _app.DisposeAsync();
            }

            _stopping.Dispose();
        }
    }

    /// <summary>Passes everything through, and tells when the socket was disposed.</summary>
    private sealed class ObservedWebSocket(WebSocket inner) : WebSocket
    {
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Disposed => _disposed.Task;

        public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;
        public override string? CloseStatusDescription => inner.CloseStatusDescription;
        public override WebSocketState State => inner.State;
        public override string? SubProtocol => inner.SubProtocol;

        public override void Abort() => inner.Abort();

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken token)
            => inner.CloseAsync(closeStatus, statusDescription, token);

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken token)
            => inner.CloseOutputAsync(closeStatus, statusDescription, token);

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<u8> buffer, CancellationToken token)
            => inner.ReceiveAsync(buffer, token);

        public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<u8> buffer, CancellationToken token)
            => inner.ReceiveAsync(buffer, token);

        public override Task SendAsync(ArraySegment<u8> buffer, WebSocketMessageType messageType, bool endOfMessage,
            CancellationToken token) => inner.SendAsync(buffer, messageType, endOfMessage, token);

        public override ValueTask SendAsync(ReadOnlyMemory<u8> buffer, WebSocketMessageType messageType, bool endOfMessage,
            CancellationToken token) => inner.SendAsync(buffer, messageType, endOfMessage, token);

        public override ValueTask SendAsync(ReadOnlyMemory<u8> buffer, WebSocketMessageType messageType,
            WebSocketMessageFlags messageFlags, CancellationToken token) => inner.SendAsync(buffer, messageType, messageFlags, token);

        public override void Dispose()
        {
            inner.Dispose();
            _disposed.TrySetResult();
        }
    }
}
