using System.IO.Pipelines;
using System.Net;

namespace Engine.Common.Core.Networking.Link;

/// <summary>
/// A way to establish Link connections (QUIC, TCP, later WebSocket). <see cref="LinkTransports"/> picks one
/// by the scheme of an address such as <c>quic://host:port</c>.
/// </summary>
public interface ILinkTransport
{
    /// <summary>The URI scheme that selects this transport, in lower case.</summary>
    string Scheme { get; }

    ValueTask<ILinkTransportListener> ListenAsync(IPEndPoint endPoint, CancellationToken token);

    /// <summary>Connects to <paramref name="address"/>, including the transport's own handshake (for example TLS).</summary>
    ValueTask<ILinkTransportConnection> ConnectAsync(Uri address, CancellationToken token);
}

public interface ILinkTransportListener : IAsyncDisposable
{
    IPEndPoint LocalEndPoint { get; }

    /// <summary>
    /// Waits for the next connection that completed the transport's handshake. Throws
    /// <see cref="OperationCanceledException"/> or <see cref="ObjectDisposedException"/> once the listener is
    /// shut down; any other exception is a single failed connection, and the listener keeps working.
    /// </summary>
    ValueTask<ILinkTransportConnection> AcceptAsync(CancellationToken token);
}

/// <summary>
/// One established connection of some transport, before Link runs on it: a bidirectional control stream plus
/// independent unidirectional streams. QUIC has them natively; single-stream transports such as TCP get them from
/// <see cref="Mux.LinkMuxConnection"/>. <see cref="LinkConnection"/> talks only to this interface.
/// </summary>
public interface ILinkTransportConnection : IAsyncDisposable
{
    IPEndPoint? RemoteEndPoint { get; }
    IPEndPoint? LocalEndPoint { get; }

    /// <summary>Client side: opens the bidirectional stream the handshake runs on.</summary>
    ValueTask<LinkTransportStream> OpenControlStreamAsync(CancellationToken token);

    /// <summary>Server side: accepts the client's control stream.</summary>
    ValueTask<LinkTransportStream> AcceptControlStreamAsync(CancellationToken token);

    /// <summary>Opens a write-only stream.</summary>
    ValueTask<LinkTransportStream> OpenOutboundStreamAsync(CancellationToken token);

    /// <summary>
    /// Waits for the peer's next write-only stream. Throws when the
    /// connection ends; <see cref="Classify"/> tells why.
    /// </summary>
    ValueTask<LinkTransportStream> AcceptInboundStreamAsync(CancellationToken token);

    /// <summary>Ends the connection and tells the peer <paramref name="errorCode"/> (see <see cref="LinkCodes"/>).</summary>
    ValueTask CloseAsync(i64 errorCode, CancellationToken token);

    /// <summary>Maps an exception thrown by this transport to the reason the connection ended.</summary>
    LinkDisconnectInfo Classify(Exception exception);
}

/// <summary>
/// One stream of a transport. Reads and writes go straight to <see cref="Stream"/>; this type adds the
/// half-close that <see cref="System.IO.Stream"/> lacks.
/// </summary>
public abstract class LinkTransportStream(Stream stream, i64 id) : IAsyncDisposable
{
    public Stream Stream { get; } = stream;

    /// <summary>Identifies the stream in logs and errors.</summary>
    public i64 Id { get; } = id;

    public bool CanRead => Stream.CanRead;
    public bool CanWrite => Stream.CanWrite;

    /// <summary>
    /// What arrives, if the transport already has it in a pipe, which saves copying it to another one. The caller calls
    /// <paramref name="onDataAvailable"/> back on a network thread when there is something new, and must complete the reader.
    /// </summary>
    internal virtual PipeReader? TakeDirectReader(Action onDataAvailable) => null;

    /// <summary>Tells the peer nothing more will be written. Data already written is still delivered.</summary>
    public abstract void CompleteWrites();

    public virtual ValueTask DisposeAsync() => Stream.DisposeAsync();

    public override string ToString() => $"{GetType().Name}({Id})";
}
