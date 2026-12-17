using System.Threading.Channels;
using Common.Networking.Link;
using Common.Networking.Link.Auth;
using Common.Networking.Rpc;
using Common.Rpc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Common.Tests.Networking;

public sealed class LinkMulticastTests
{
    private readonly IRpcSystemDescriptor _pong = RpcSystemDescriptors.Get<ILatencyClient>();

    [Fact]
    public async Task OneCallReachesEveryTargetInOrder()
    {
        using var timeout = LinkTestPeer.TestDeadline();
        await using var pairs = await Pairs.ConnectAsync(3, _pong, timeout.Token);
        var multicast = pairs.Multicast();

        multicast.Proxy.Pong(1);
        multicast.Proxy.Pong(2);

        Assert.Empty(multicast.Failures);
        foreach (var received in pairs.Received)
        {
            Assert.Equal(1, await received.Reader.ReadAsync(timeout.Token));
            Assert.Equal(2, await received.Reader.ReadAsync(timeout.Token));
        }
    }

    [Fact]
    public async Task BufferedCallsReachEveryConnectionInOrder()
    {
        using var timeout = LinkTestPeer.TestDeadline();
        await using var pairs = await Pairs.ConnectAsync(3, _pong, timeout.Token);
        var buffer = pairs.Buffer();

        // The second round reuses the memory while the first may still be on its way.
        for (var round = 0; round < 2; round++)
        {
            buffer.Clear();
            var calls = new List<RpcCall>();
            for (var i = 0; i < 5000; i++)
            {
                buffer.Proxy.Pong(round * 5000 + i);
                calls.Add(buffer.Last);
            }

            Parallel.ForEach(pairs.Servers,
                server => server.StreamHandler.GetStreamFor<ILatencyClient>().WriteMessages([.. calls]));
        }

        foreach (var received in pairs.Received)
            for (var i = 0; i < 10_000; i++) Assert.Equal(i, await received.Reader.ReadAsync(timeout.Token));
    }

    [Fact]
    public async Task AClosedConnectionTakesNoBufferedCalls()
    {
        using var timeout = LinkTestPeer.TestDeadline();
        await using var pairs = await Pairs.ConnectAsync(1, _pong, timeout.Token);
        var buffer = pairs.Buffer();
        buffer.Proxy.Pong(1);
        var stream = pairs.Servers[0].StreamHandler.GetStreamFor<ILatencyClient>();
        await pairs.Servers[0].Link.CloseAsync().WaitAsync(timeout.Token);

        Assert.Throws<RpcConnectionClosedException>(() => stream.WriteMessages([buffer.Last]));
        Assert.Equal(0, pairs.Servers[0].Link.SendBufferedBytes);
    }

    [Fact]
    public async Task AClosedTargetIsReportedAndTheOthersStillGetTheCall()
    {
        using var timeout = LinkTestPeer.TestDeadline();
        await using var pairs = await Pairs.ConnectAsync(3, _pong, timeout.Token);
        var multicast = pairs.Multicast();
        await pairs.Servers[1].Link.CloseAsync().WaitAsync(timeout.Token);

        multicast.Proxy.Pong(7);

        var failure = Assert.Single(multicast.Failures);
        Assert.Same(pairs.Servers[1], failure.Target);
        Assert.IsType<RpcConnectionClosedException>(failure.Error);
        Assert.Equal(7, await pairs.Received[0].Reader.ReadAsync(timeout.Token));
        Assert.Equal(7, await pairs.Received[2].Reader.ReadAsync(timeout.Token));
    }

    [Fact]
    public async Task ATargetWithoutTheSystemIsReported()
    {
        using var timeout = LinkTestPeer.TestDeadline();
        await using var pairs = await Pairs.ConnectAsync(1, _pong, timeout.Token);
        await using var unrelated = await Pairs.ConnectAsync(1, descriptorCalled: null, timeout.Token);
        var multicast = pairs.Multicast();
        multicast.Targets.Add(unrelated.Servers[0]);

        multicast.Proxy.Pong(3);

        Assert.IsType<RpcSystemNotAvailableException>(Assert.Single(multicast.Failures).Error);
        Assert.Equal(3, await pairs.Received[0].Reader.ReadAsync(timeout.Token));
    }

    [Fact]
    public async Task FailuresOnlyDescribeTheLastCall()
    {
        using var timeout = LinkTestPeer.TestDeadline();
        await using var pairs = await Pairs.ConnectAsync(2, _pong, timeout.Token);
        var multicast = pairs.Multicast();
        await pairs.Servers[0].Link.CloseAsync().WaitAsync(timeout.Token);

        multicast.Proxy.Pong(1);
        Assert.Single(multicast.Failures);

        multicast.Targets.Remove(pairs.Servers[0]);
        multicast.Proxy.Pong(2);
        Assert.Empty(multicast.Failures);
    }

    /// <summary>Server-side peers that call <c>ILatencyClient</c> on one client each.</summary>
    private sealed class Pairs : IAsyncDisposable
    {
        private readonly List<LinkTestPeer> _clients = [];
        private readonly RpcSystemRegistry _serverRegistry;

        private Pairs(RpcSystemRegistry serverRegistry) => _serverRegistry = serverRegistry;

        public List<LinkTestPeer> Servers { get; } = [];
        public List<Channel<i64>> Received { get; } = [];

        /// <param name="descriptorCalled">The callback the servers call; <c>null</c> for connections without it.</param>
        public static async Task<Pairs> ConnectAsync(i32 count, IRpcSystemDescriptor? descriptorCalled, CancellationToken token)
        {
            RpcProxyRegistration[] proxies = descriptorCalled is null ? [] : [new(descriptorCalled)];
            var pairs = new Pairs(new RpcSystemRegistry(NullLogger<RpcSystemRegistry>.Instance, proxies, []));
            for (var i = 0; i < count; i++)
            {
                var received = Channel.CreateUnbounded<i64>();
                var server = new LinkTestPeer(proxies, []);
                var client = new LinkTestPeer([], descriptorCalled is null ? [] : [new(descriptorCalled, new PongReceiver(received.Writer))]);
                var called = new LinkCalledSystems();
                if (descriptorCalled is not null)
                    called.Add(descriptorCalled.SystemId, LinkRole.Public);
                await LinkTestPeer.ConnectAsync(client.Link, server.Link,
                    new(new LinkServedSystems(), called, LinkAccessPolicy.TrustTokens, new NoLinkTokenValidator()), token);
                client.Link.PollContinuously(client);
                pairs.Servers.Add(server);
                pairs._clients.Add(client);
                pairs.Received.Add(received);
            }

            return pairs;
        }

        public LinkMulticast<ILatencyClient> Multicast()
        {
            var multicast = new LinkMulticast<ILatencyClient>(_serverRegistry);
            multicast.Targets.AddRange(Servers);
            return multicast;
        }

        public RpcCallBuffer<ILatencyClient> Buffer() => new(_serverRegistry);

        public async ValueTask DisposeAsync()
            => await Task.WhenAll(_clients.Concat(Servers).Select(peer => peer.Link.CloseAsync()));
    }

    private sealed class PongReceiver(ChannelWriter<i64> received) : ILatencyClient
    {
        public void Pong(i64 timestamp) => received.TryWrite(timestamp);
    }
}
