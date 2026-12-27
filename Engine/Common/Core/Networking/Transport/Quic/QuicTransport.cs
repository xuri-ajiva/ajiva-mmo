using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Authentication;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Rpc;
using Engine.Interception;

namespace Engine.Common.Core.Networking.Transport.Quic;

/// <summary>
/// QUIC with TLS 1.3. The server uses a self-signed certificate and clients accept any certificate, so this
/// encrypts but does not authenticate the server yet.
/// </summary>
[ExcludeFromInterception]
public sealed class QuicTransport : ILinkTransport
{
    public const string SchemeName = "quic";
    private static readonly List<SslApplicationProtocol> ApplicationProtocols = [new("ajiva-quic")];

    public string Scheme => SchemeName;

    public async ValueTask<ILinkTransportListener> ListenAsync(IPEndPoint endPoint, CancellationToken token)
    {
        var connectionOptions = ConnectionOptions<QuicServerConnectionOptions>();
        connectionOptions.ServerAuthenticationOptions = new SslServerAuthenticationOptions
        {
            ApplicationProtocols = ApplicationProtocols,
            ServerCertificate = CertificateHelper.GenerateManualCertificate(),
            ClientCertificateRequired = false,
            AllowTlsResume = true,
            AllowRenegotiation = false,
        };

        var listener = await QuicListener.ListenAsync(new QuicListenerOptions
        {
            ListenEndPoint = endPoint,
            ListenBacklog = 100,
            ApplicationProtocols = ApplicationProtocols,
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(connectionOptions),
        }, token);
        return new QuicTransportListener(listener);
    }

    public async ValueTask<ILinkTransportConnection> ConnectAsync(Uri address, CancellationToken token)
    {
        var options = ConnectionOptions<QuicClientConnectionOptions>();
        options.RemoteEndPoint = LinkAddress.ToEndPoint(address);
        options.ClientAuthenticationOptions = new SslClientAuthenticationOptions
        {
            ApplicationProtocols = ApplicationProtocols,
            RemoteCertificateValidationCallback = (_, _, _, _) => true,
            TargetHost = address.IdnHost,
            EnabledSslProtocols = SslProtocols.Tls13,
        };
        return new QuicTransportConnection(await QuicConnection.ConnectAsync(options, token));
    }

    private static TOptions ConnectionOptions<TOptions>() where TOptions : QuicConnectionOptions, new() => new()
    {
        DefaultCloseErrorCode = LinkCodes.Normal,
        DefaultStreamErrorCode = LinkCodes.Normal,
        IdleTimeout = LinkConnection.IdleTimeout,
        KeepAliveInterval = LinkConnection.IdleTimeout / 3,
        HandshakeTimeout = TimeSpan.FromSeconds(15),
        // One control stream per connection, plus one unidirectional stream per system and direction.
        MaxInboundBidirectionalStreams = 4,
        MaxInboundUnidirectionalStreams = 256,
    };
}

public static class QuicLinkBuilderExtensions
{
    public static LinkBuilder AddQuic(this LinkBuilder link) => link.AddTransport(new QuicTransport());
}

[ExcludeFromInterception]
public sealed class QuicTransportListener(QuicListener listener) : ILinkTransportListener
{
    public IPEndPoint LocalEndPoint => listener.LocalEndPoint;

    public async ValueTask<ILinkTransportConnection> AcceptAsync(CancellationToken token)
        => new QuicTransportConnection(await listener.AcceptConnectionAsync(token));

    public ValueTask DisposeAsync() => listener.DisposeAsync();
}

/// <summary>
/// Link over one QUIC connection: a bidirectional control stream for the handshake, then one unidirectional
/// stream per system and direction. Close codes travel in QUIC's CONNECTION_CLOSE frame.
/// </summary>
[ExcludeFromInterception]
public sealed class QuicTransportConnection(QuicConnection connection) : ILinkTransportConnection
{
    public IPEndPoint? RemoteEndPoint => connection.RemoteEndPoint;
    public IPEndPoint? LocalEndPoint => connection.LocalEndPoint;

    public async ValueTask<LinkTransportStream> OpenControlStreamAsync(CancellationToken token)
        => new QuicTransportStream(await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token));

    public async ValueTask<LinkTransportStream> AcceptControlStreamAsync(CancellationToken token)
    {
        var stream = await connection.AcceptInboundStreamAsync(token);
        if (stream.Type == QuicStreamType.Bidirectional)
            return new QuicTransportStream(stream);

        await stream.DisposeAsync();
        throw new RpcProtocolException("The first stream must be the bidirectional control stream.");
    }

    public async ValueTask<LinkTransportStream> OpenOutboundStreamAsync(CancellationToken token)
        => new QuicTransportStream(await connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, token));

    public async ValueTask<LinkTransportStream> AcceptInboundStreamAsync(CancellationToken token)
    {
        var stream = await connection.AcceptInboundStreamAsync(token);
        if (stream.Type == QuicStreamType.Unidirectional)
            return new QuicTransportStream(stream);

        await stream.DisposeAsync();
        throw new RpcProtocolException("Peer opened an unexpected bidirectional stream.");
    }

    public ValueTask CloseAsync(i64 errorCode, CancellationToken token) => connection.CloseAsync(errorCode, token);

    public LinkDisconnectInfo Classify(Exception exception) => exception switch
    {
        QuicException quic => quic.QuicError switch
        {
            QuicError.ConnectionAborted or QuicError.StreamAborted =>
                new LinkDisconnectInfo(LinkDisconnectReason.RemoteClose, quic.ApplicationErrorCode, quic),
            QuicError.ConnectionIdle or QuicError.ConnectionTimeout =>
                new LinkDisconnectInfo(LinkDisconnectReason.Timeout, null, quic),
            QuicError.OperationAborted =>
                new LinkDisconnectInfo(LinkDisconnectReason.LocalClose, null, quic),
            _ => new LinkDisconnectInfo(LinkDisconnectReason.TransportError, null, quic),
        },
        _ => LinkDisconnectInfo.From(exception),
    };

    public ValueTask DisposeAsync() => connection.DisposeAsync();
}

[ExcludeFromInterception]
public sealed class QuicTransportStream(QuicStream stream) : LinkTransportStream(stream, stream.Id)
{
    public override void CompleteWrites() => stream.CompleteWrites();
}
