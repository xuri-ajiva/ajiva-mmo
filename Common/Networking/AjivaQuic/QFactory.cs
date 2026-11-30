using System.Net;
using Common.Networking.Link;
using Common.Networking.Replay;
using Common.Rpc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Common.Networking.AjivaQuic;

/// <summary>Creates servers and clients on the transport an address or scheme names (QUIC unless stated).</summary>
public class QFactory(LinkTransports transports, IServiceProvider provider)
{
    /// <param name="services">
    /// Where the server resolves the systems it serves and its connections' scopes; the root provider if <c>null</c>.
    /// Pass a scope's provider for a server that belongs to that scope.
    /// </param>
    public QServer CreateServer(i32 port, IServiceProvider? services = null)
        => CreateServer(new IPEndPoint(IPAddress.Any, port), services: services);

    /// <param name="endPoint">Where to listen; <c>null</c> listens on every interface on a free port.</param>
    /// <param name="scheme">The transport, see <see cref="LinkTransports"/>.</param>
    /// <param name="services">As in <see cref="CreateServer(i32, IServiceProvider?)"/>.</param>
    public QServer CreateServer(IPEndPoint? endPoint, string scheme = LinkTransports.DefaultScheme,
        IServiceProvider? services = null)
    {
        services ??= provider;
        return new(transports.Get(scheme), endPoint ?? new IPEndPoint(IPAddress.IPv6Any, 0), services,
            services.GetRequiredService<ILogger<QServer>>());
    }

    public QClient CreateClient(IPEndPoint? endPoint = null)
        => CreateClient(endPoint is null ? null : LinkAddress.From(LinkTransports.DefaultScheme, endPoint));

    /// <param name="address">The default address for <see cref="QClient.ConnectAsync"/>; see <see cref="LinkAddress"/>.</param>
    public QClient CreateClient(Uri? address)
        => new(transports, address, provider.GetRequiredService<RpcSystemRegistry>(),
            provider.GetRequiredService<ILogger<QClient>>());

    /// <summary>Reads a recording to play into this process's implementations; see <see cref="LinkReplay"/>.</summary>
    /// <exception cref="InvalidDataException">Not a recording this version can read.</exception>
    public LinkReplay LoadReplay(Stream recording)
        => LinkReplay.Load(recording, provider.GetRequiredService<RpcSystemRegistry>(),
            provider.GetRequiredService<ILogger<LinkReplay>>());
}
