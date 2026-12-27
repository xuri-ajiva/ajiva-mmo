using Engine.Common.Core;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tests.Common.Networking;

/// <summary>One side of a <see cref="LinkConnection"/> over an in-memory transport, with its own registry.</summary>
internal sealed class LinkTestPeer : IRpcContext
{
    private readonly RpcSystemRegistry _registry;

    /// <param name="closeWithPeer">
    /// Close this side when the connection closes, as LinkServer and LinkClient do. Without it the peer stays open
    /// after a close, like an unresponsive one, and the side that closes waits out its grace periods.
    /// </param>
    public LinkTestPeer(RpcProxyRegistration[] proxies, RpcImplementationRegistration[] implementations,
        LinkMetrics? metrics = null, Instrumentation? instrumentation = null, bool closeWithPeer = true)
    {
        _registry = new RpcSystemRegistry(NullLogger<RpcSystemRegistry>.Instance, proxies, implementations);
        Link = new LinkConnection(_registry, Logger, this, "mux", metrics, instrumentation);
        if (closeWithPeer)
            Link.Closed += info => _ = Link.CloseAsync();
    }

    public LinkConnection Link { get; }
    public IStreamHandler StreamHandler => Link;
    public ILogger Logger => NullLogger.Instance;

    public T GetProxy<T>() where T : IRpcSystem => _registry.CreateProxy<T>(this);

    public static async Task ConnectAsync(LinkConnection client, LinkConnection server, LinkServerAccess access,
        CancellationToken token, LinkAccessToken? accessToken = null)
    {
        var (clientTransport, serverTransport) = LinkMuxConnectionTests.CreatePair();
        await Task.WhenAll(client.InitClientAsync(clientTransport, accessToken, token),
            server.InitServerAsync(serverTransport, access, token)).WaitAsync(token);
    }

    public static CancellationTokenSource TestDeadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        return deadline;
    }
}
