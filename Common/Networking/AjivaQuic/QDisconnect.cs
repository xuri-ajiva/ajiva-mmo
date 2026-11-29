using Common.Networking.Link;
using Common.Networking.Rpc;

namespace Common.Networking.AjivaQuic;

public enum QDisconnectReason
{
    /// <summary>This side closed the connection.</summary>
    LocalClose,

    /// <summary>The peer closed the connection; see <see cref="LinkDisconnectInfo.ErrorCode"/>.</summary>
    RemoteClose,

    /// <summary>The peer stopped responding (idle / keep-alive timeout).</summary>
    Timeout,

    /// <summary>The peer sent data that violates the RPC protocol.</summary>
    ProtocolError,

    /// <summary>Network or transport failure.</summary>
    TransportError,

    /// <summary>
    /// The peer did not read fast enough: this side's queued outbound data passed
    /// <see cref="LinkConnection.SendBufferLimit"/>, so this side closed the connection.
    /// </summary>
    SendBufferFull,
}

/// <summary>Application error codes the closing side sends to its peer.</summary>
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

public sealed record LinkDisconnectInfo(QDisconnectReason Reason, i64? ErrorCode = null, Exception? Exception = null)
{
    /// <summary>Transport-independent classification. Transports map their own exceptions first
    /// (<see cref="ILinkTransportConnection.Classify"/>) and fall back to this.</summary>
    public static LinkDisconnectInfo From(Exception exception) => exception switch
    {
        RpcProtocolException => new LinkDisconnectInfo(QDisconnectReason.ProtocolError, QCloseCodes.ProtocolError, exception),
        _ => new LinkDisconnectInfo(QDisconnectReason.TransportError, null, exception),
    };

    public override string ToString()
        => ErrorCode is { } code ? $"{Reason} (code {code})" : Reason.ToString();
}
