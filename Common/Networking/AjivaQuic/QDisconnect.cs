using System.Net.Quic;
using Common.Networking.Rpc;

namespace Common.Networking.AjivaQuic;

public enum QDisconnectReason
{
    /// <summary>This side closed the connection.</summary>
    LocalClose,

    /// <summary>The peer closed the connection; see <see cref="QDisconnectInfo.ErrorCode"/>.</summary>
    RemoteClose,

    /// <summary>The peer stopped responding (idle / keep-alive timeout).</summary>
    Timeout,

    /// <summary>The peer sent data that violates the RPC protocol.</summary>
    ProtocolError,

    /// <summary>Network or QUIC failure.</summary>
    TransportError,

    /// <summary>
    /// The peer did not read fast enough: this side's queued outbound data passed
    /// <see cref="QConnectionStreamHandler.SendBufferLimit"/>, so this side closed the connection.
    /// </summary>
    SendBufferFull,
}

/// <summary>Application error codes sent in the QUIC CONNECTION_CLOSE frame.</summary>
public static class QCloseCodes
{
    public const i64 Normal = 0;
    public const i64 ProtocolError = 1;
    public const i64 ServerShutdown = 2;
    public const i64 HandshakeFailed = 3;
    public const i64 Kicked = 4;

    /// <summary>The closing side's send buffer limit was exceeded because this side did not read fast enough.</summary>
    public const i64 SendBufferFull = 5;
}

public sealed record QDisconnectInfo(QDisconnectReason Reason, i64? ErrorCode = null, Exception? Exception = null)
{
    public static QDisconnectInfo From(Exception exception) => exception switch
    {
        QuicException quic => quic.QuicError switch
        {
            QuicError.ConnectionAborted or QuicError.StreamAborted =>
                new QDisconnectInfo(QDisconnectReason.RemoteClose, quic.ApplicationErrorCode, quic),
            QuicError.ConnectionIdle or QuicError.ConnectionTimeout =>
                new QDisconnectInfo(QDisconnectReason.Timeout, null, quic),
            QuicError.OperationAborted =>
                new QDisconnectInfo(QDisconnectReason.LocalClose, null, quic),
            _ => new QDisconnectInfo(QDisconnectReason.TransportError, null, quic),
        },
        RpcProtocolException => new QDisconnectInfo(QDisconnectReason.ProtocolError, QCloseCodes.ProtocolError, exception),
        _ => new QDisconnectInfo(QDisconnectReason.TransportError, null, exception),
    };

    public override string ToString()
        => ErrorCode is { } code ? $"{Reason} (code {code})" : Reason.ToString();
}
