using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Channels;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Mux;
using Engine.Interception;

namespace Engine.Common.Core.Networking.Transport.Tcp;

public enum TcpSecurity
{
    /// <summary>TLS 1.3 over TCP. Scheme <c>tcp+tls</c>. Use it for every connection a game client makes.</summary>
    Tls,

    /// <summary>
    /// Plain TCP. Scheme <c>tcp</c>. Only for links where both ends already trust the network, for example a server
    /// worker the cluster manager started itself.
    /// </summary>
    Plain,
}

/// <summary>
/// One TCP connection per peer, with Link's streams multiplexed on it by <see cref="LinkMuxConnection"/>. TLS uses
/// the same self-signed certificate as QUIC, so it encrypts but does not authenticate the server yet.
/// </summary>
[ExcludeFromInterception]
public sealed class TcpTransport(TcpSecurity security) : ILinkTransport
{
    public const string PlainScheme = "tcp";
    public const string TlsScheme = "tcp+tls";
    private static readonly List<SslApplicationProtocol> ApplicationProtocols = [new("ajiva-link")];

    public TcpSecurity Security => security;
    public string Scheme => security == TcpSecurity.Tls ? TlsScheme : PlainScheme;

    public ValueTask<ILinkTransportListener> ListenAsync(IPEndPoint endPoint, CancellationToken token)
    {
        var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            if (endPoint.AddressFamily == AddressFamily.InterNetworkV6)
                socket.DualMode = true;
            socket.Bind(endPoint);
            socket.Listen(100);
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        var tls = security == TcpSecurity.Tls
            ? new SslServerAuthenticationOptions
            {
                ApplicationProtocols = ApplicationProtocols,
                ServerCertificate = CertificateHelper.GenerateManualCertificate(),
                ClientCertificateRequired = false,
                EnabledSslProtocols = SslProtocols.Tls13,
            }
            : null;
        return ValueTask.FromResult<ILinkTransportListener>(new TcpTransportListener(socket, tls));
    }

    public async ValueTask<ILinkTransportConnection> ConnectAsync(Uri address, CancellationToken token)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        Stream? stream = null;
        try
        {
            await socket.ConnectAsync(LinkAddress.ToEndPoint(address), token);
            stream = new NetworkStream(socket, ownsSocket: true);
            if (security == TcpSecurity.Tls)
            {
                var tls = new SslStream(stream, leaveInnerStreamOpen: false);
                stream = tls;
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = address.IdnHost,
                    ApplicationProtocols = ApplicationProtocols,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    RemoteCertificateValidationCallback = (_, _, _, _) => true,
                }, token);
            }

            return CreateConnection(socket, stream, isClient: true);
        }
        catch
        {
            if (stream is not null) await stream.DisposeAsync();
            socket.Dispose();
            throw;
        }
    }

    internal static LinkMuxConnection CreateConnection(Socket socket, Stream stream, bool isClient)
        => new(new TcpDuplexStream(socket, stream), isClient, LinkConnection.IdleTimeout);
}

/// <summary>
/// Accepts sockets on its own loop and runs each TLS handshake separately, so a slow client can't hold up the
/// clients behind it.
/// </summary>
[ExcludeFromInterception]
public sealed class TcpTransportListener : ILinkTransportListener
{
    private union Accepted(ILinkTransportConnection, Exception);

    private readonly Socket _socket;
    private readonly SslServerAuthenticationOptions? _tls;
    private readonly Channel<Accepted> _accepted =
        Channel.CreateUnbounded<Accepted>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<Task, byte> _handshakes = new();
    private readonly Task _acceptLoop;
    private i32 _disposed;

    internal TcpTransportListener(Socket socket, SslServerAuthenticationOptions? tls)
    {
        _socket = socket;
        _tls = tls;
        LocalEndPoint = (IPEndPoint)socket.LocalEndPoint!;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public IPEndPoint LocalEndPoint { get; }

    public async ValueTask<ILinkTransportConnection> AcceptAsync(CancellationToken token)
    {
        Accepted accepted;
        try
        {
            accepted = await _accepted.Reader.ReadAsync(token);
        }
        catch (ChannelClosedException)
        {
            throw new ObjectDisposedException(nameof(TcpTransportListener));
        }

        return accepted switch
        {
            ILinkTransportConnection connection => connection,
            Exception failure => throw new IOException("An incoming TCP connection failed.", failure),
        };
    }

    private async Task AcceptLoopAsync()
    {
        while (true)
        {
            Socket socket;
            try
            {
                socket = await _socket.AcceptAsync(_stop.Token);
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException e)
            {
                _accepted.Writer.TryWrite(e); // one client reset its connection while being accepted
                continue;
            }

            var handshake = EstablishAsync(socket);
            _handshakes.TryAdd(handshake, 0);
            _ = handshake.ContinueWith(t => _handshakes.TryRemove(t, out _), TaskScheduler.Default);
        }
    }

    private async Task EstablishAsync(Socket socket)
    {
        Stream? stream = null;
        try
        {
            socket.NoDelay = true;
            stream = new NetworkStream(socket, ownsSocket: true);
            if (_tls is not null)
            {
                var tls = new SslStream(stream, leaveInnerStreamOpen: false);
                stream = tls;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(LinkConnection.HandshakeTimeout);
                await tls.AuthenticateAsServerAsync(_tls, timeout.Token);
            }

            var connection = TcpTransport.CreateConnection(socket, stream, isClient: false);
            if (!_accepted.Writer.TryWrite(connection))
                await connection.DisposeAsync(); // the listener was closed meanwhile
        }
        catch (Exception e)
        {
            if (stream is not null) await stream.DisposeAsync();
            socket.Dispose();
            if (!_stop.IsCancellationRequested)
                _accepted.Writer.TryWrite(e);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        await _stop.CancelAsync();
        _socket.Dispose();
        await _acceptLoop;
        await Task.WhenAll(_handshakes.Keys);
        _accepted.Writer.TryComplete();
        while (_accepted.Reader.TryRead(out var left))
        {
            if (left is ILinkTransportConnection connection)
                await connection.DisposeAsync();
        }

        _stop.Dispose();
    }
}

[ExcludeFromInterception]
internal sealed class TcpDuplexStream(Socket socket, Stream stream) : LinkDuplexStream
{
    private readonly IPEndPoint? _local = socket.LocalEndPoint as IPEndPoint;
    private readonly IPEndPoint? _remote = socket.RemoteEndPoint as IPEndPoint;

    public override Stream Stream => stream;
    public override IPEndPoint? LocalEndPoint => _local;
    public override IPEndPoint? RemoteEndPoint => _remote;

    public override async ValueTask ShutdownSendAsync()
    {
        if (stream is SslStream tls)
            await tls.ShutdownAsync();
        socket.Shutdown(SocketShutdown.Send);
    }

    public override ValueTask DisposeAsync() => stream.DisposeAsync();
}

public static class TcpLinkBuilderExtensions
{
    /// <summary>Adds a TCP transport; call it once per <see cref="TcpSecurity"/> this side should support.</summary>
    public static LinkBuilder AddTcp(this LinkBuilder link, TcpSecurity security)
        => link.AddTransport(new TcpTransport(security));
}
