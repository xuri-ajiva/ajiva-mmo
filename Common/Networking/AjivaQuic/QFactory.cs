using System.Net;
using Common.Networking.Link;
using Common.Rpc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Common.Networking.AjivaQuic;

/// <summary>Creates servers and clients on the transport an address or scheme names (QUIC unless stated).</summary>
public class QFactory(LinkTransports transports, IServiceProvider provider)
{
    public QServer CreateServer(i32 port) => CreateServer(new IPEndPoint(IPAddress.Any, port));

    /// <param name="endPoint">Where to listen; <c>null</c> listens on every interface on a free port.</param>
    public QServer CreateServer(IPEndPoint? endPoint, string scheme = LinkTransports.DefaultScheme)
        => new(transports.Get(scheme), endPoint ?? new IPEndPoint(IPAddress.IPv6Any, 0), provider,
            provider.GetRequiredService<ILogger<QServer>>());

    public QClient CreateClient(IPEndPoint? endPoint = null)
        => CreateClient(endPoint is null ? null : LinkAddress.From(LinkTransports.DefaultScheme, endPoint));

    /// <param name="address">The default address for <see cref="QClient.ConnectAsync"/>; see <see cref="LinkAddress"/>.</param>
    public QClient CreateClient(Uri? address)
        => new(transports, address, provider.GetRequiredService<RpcSystemRegistry>(),
            provider.GetRequiredService<ILogger<QClient>>());
}
