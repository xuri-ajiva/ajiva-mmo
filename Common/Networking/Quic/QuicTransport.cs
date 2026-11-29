using System.Net;
using System.Net.Quic;
using Common.Networking.AjivaQuic;
using Common.Networking.Link;
using Common.Networking.Rpc;
using Interception;

namespace Common.Networking.Quic;

/// <summary>
/// Link over one QUIC connection: a bidirectional control stream for the handshake, then one unidirectional
/// stream per system and direction. Close codes travel in QUIC's CONNECTION_CLOSE frame.
/// </summary>
[ExcludeFromInterception]
public sealed class QuicTransportConnection(QuicConnection connection) : ILinkTransportConnection
{
    public IPEndPoint? RemoteEndPoint => connection.RemoteEndPoint;
    public IPEndPoint? LocalEndPoint => connection.LocalEndPoint;
    public bool SupportsStreams => true;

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
                new LinkDisconnectInfo(QDisconnectReason.RemoteClose, quic.ApplicationErrorCode, quic),
            QuicError.ConnectionIdle or QuicError.ConnectionTimeout =>
                new LinkDisconnectInfo(QDisconnectReason.Timeout, null, quic),
            QuicError.OperationAborted =>
                new LinkDisconnectInfo(QDisconnectReason.LocalClose, null, quic),
            _ => new LinkDisconnectInfo(QDisconnectReason.TransportError, null, quic),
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
