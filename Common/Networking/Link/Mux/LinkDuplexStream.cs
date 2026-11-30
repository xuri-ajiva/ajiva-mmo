using System.Net;
using Common.Networking.AjivaQuic;

namespace Common.Networking.Link.Mux;

/// <summary>
/// One ordered, reliable byte stream per connection, as TCP or a WebSocket provides.
/// <see cref="LinkMuxConnection"/> builds Link's streams on top of it.
/// </summary>
public abstract class LinkDuplexStream : IAsyncDisposable
{
    /// <summary>Read by one task and written by another at the same time.</summary>
    public abstract Stream Stream { get; }

    public abstract IPEndPoint? LocalEndPoint { get; }
    public abstract IPEndPoint? RemoteEndPoint { get; }

    /// <summary>Tells the peer nothing more will be written (TCP FIN, TLS close_notify). Reading continues.</summary>
    public abstract ValueTask ShutdownSendAsync();

    public abstract ValueTask DisposeAsync();
}

/// <summary>Thrown by a transport's streams and accept calls once its connection has ended.</summary>
public sealed class LinkTransportClosedException(LinkDisconnectInfo info)
    : IOException($"The connection has ended: {info}.", info.Exception)
{
    public LinkDisconnectInfo Info { get; } = info;
}
