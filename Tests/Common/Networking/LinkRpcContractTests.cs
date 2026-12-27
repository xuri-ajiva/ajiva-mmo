using System.Threading.Channels;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Replay;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tests.Common.Networking;

public sealed class LinkRpcContractTests
{
    [Fact]
    public async Task GeneratedCallsAndCallbacksKeepTheirValuesAndOrder()
    {
        using var timeout = TestDeadline();
        var token = timeout.Token;
        var replies = Channel.CreateUnbounded<i64>();
        var ping = RpcSystemDescriptors.Get<ILatency>();
        var pong = RpcSystemDescriptors.Get<ILatencyClient>();
        var server = new RpcPeer([new(pong)], []);
        var client = new RpcPeer([new(ping)], [new(pong, new PongReceiver(replies.Writer))]);
        await using var serverLink = server.Link;
        await using var clientLink = client.Link;
        var served = new LinkServedSystems();
        served.AddPerConnection(ping, LinkRole.Public, gated: false, context => new PingResponder(context));
        var called = new LinkCalledSystems();
        called.Add(pong.SystemId, LinkRole.Public);

        await ConnectAsync(clientLink, serverLink, Access(served, called), token);
        serverLink.PollContinuously(server);
        clientLink.PollContinuously(client);

        var proxy = client.GetProxy<ILatency>();
        i64[] timestamps = [0, i64.MinValue, -1, i64.MaxValue, 1234];
        foreach (var timestamp in timestamps)
            proxy.Ping(timestamp);

        foreach (var expected in timestamps)
            Assert.Equal(expected, await replies.Reader.ReadAsync(token));

        await serverLink.CloseAsync(LinkCodes.Kicked).WaitAsync(token);
        var disconnect = await clientLink.Completion.WaitAsync(token);
        Assert.Equal(LinkDisconnectReason.RemoteClose, disconnect.Reason);
        Assert.Equal(LinkCodes.Kicked, disconnect.ErrorCode);
        Assert.Throws<RpcConnectionClosedException>(() => proxy.Ping(1));
    }

    [Fact]
    public async Task AProxyForAnUnservedSystemRejectsCalls()
    {
        using var timeout = TestDeadline();
        var token = timeout.Token;
        var server = new RpcPeer([], []);
        var client = new RpcPeer([new(RpcSystemDescriptors.Get<ILatency>())], []);
        await using var serverLink = server.Link;
        await using var clientLink = client.Link;

        await ConnectAsync(clientLink, serverLink, Access(new(), new()), token);

        var proxy = client.GetProxy<ILatency>();
        Assert.Throws<RpcSystemNotAvailableException>(() => proxy.Ping(1));
        Assert.False(clientLink.IsClosed);
    }

    [Theory]
    [InlineData(LinkRole.Management, true, true)]
    [InlineData(LinkRole.Management, false, false)]
    [InlineData(LinkRole.Public, true, false)]
    public async Task NegotiationRequiresBothTheRoleAndTheGrant(LinkRole role, bool grant, bool expected)
    {
        using var timeout = TestDeadline();
        var token = timeout.Token;
        var ping = RpcSystemDescriptors.Get<ILatency>();
        var received = new TaskCompletionSource<i64>(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new RpcPeer([], []);
        var client = new RpcPeer([new(ping)], []);
        await using var serverLink = server.Link;
        await using var clientLink = client.Link;
        var served = new LinkServedSystems();
        served.AddPerConnection(ping, LinkRole.Management, gated: true, _ => new PingReceiver(received));
        var signer = new LinkTokenSigner(new u8[LinkTokenSigner.MinKeyBytes], TimeProvider.System);
        var accessToken = signer.Issue(new(role, grant ? [ping.SystemId] : []), TimeSpan.FromMinutes(1));

        await ConnectAsync(clientLink, serverLink, new(served, new(), LinkAccessPolicy.TrustTokens, signer),
            token, accessToken);

        var proxy = client.GetProxy<ILatency>();
        if (expected)
        {
            serverLink.PollContinuously(server);
            proxy.Ping(42);
            Assert.Equal(42, await received.Task.WaitAsync(token));
        }
        else
        {
            Assert.Throws<RpcSystemNotAvailableException>(() => proxy.Ping(42));
            Assert.Empty(clientLink.Mappings);
        }
    }

    [Fact]
    public async Task ReplayPreservesTheReceivedPayloadBeforeItsHandlerMutatesIt()
    {
        using var timeout = TestDeadline();
        var token = timeout.Token;
        using var capture = new MemoryStream();
        var descriptor = RpcSystemDescriptors.Get<IMutableRecordingRpc>();
        var live = new MutablePayloadReceiver();
        var server = new RpcPeer([], []);
        var client = new RpcPeer([new(descriptor)], []);
        await using var serverLink = server.Link;
        await using var clientLink = client.Link;
        var served = new LinkServedSystems();
        served.Add(descriptor.SystemId, LinkRole.Public, gated: false, new(descriptor, live));
        await ConnectAsync(clientLink, serverLink, Access(served, new()), token);

        await using (var recorder = new LinkRecorder(capture, ownsOutput: false))
        {
            serverLink.Record(recorder, "server");
            serverLink.PollContinuously(server);

            i32[] values = [1, -2, i32.MaxValue];
            client.GetProxy<IMutableRecordingRpc>().Update(values);
            Assert.Equal(values, await live.Received.Task.WaitAsync(token));
            Assert.Equal([1, -2, i32.MaxValue], values);
            await clientLink.CloseAsync().WaitAsync(token);
            await serverLink.Completion.WaitAsync(token);
            Assert.Equal(1, recorder.CallCount);
        }

        capture.Position = 0;
        var target = new MutablePayloadReceiver();
        var registry = new RpcSystemRegistry(NullLogger<RpcSystemRegistry>.Instance, [], [new(descriptor, target)]);
        var replay = LinkReplay.Load(capture, registry, NullLogger.Instance);
        replay.Start(realTime: false);
        Assert.Equal(1, replay.Poll());
        var replayed = await target.Received.Task.WaitAsync(token);
        Assert.Equal([1, -2, i32.MaxValue], replayed);
    }

    private static async Task ConnectAsync(LinkConnection client, LinkConnection server, LinkServerAccess access,
        CancellationToken token, LinkAccessToken? accessToken = null)
    {
        var (clientTransport, serverTransport) = LinkMuxConnectionTests.CreatePair();
        await Task.WhenAll(client.InitClientAsync(clientTransport, accessToken, token),
            server.InitServerAsync(serverTransport, access, token)).WaitAsync(token);
    }

    private static CancellationTokenSource TestDeadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        return deadline;
    }

    private static LinkServerAccess Access(LinkServedSystems served, LinkCalledSystems called) =>
        new(served, called, LinkAccessPolicy.TrustTokens, new NoLinkTokenValidator());

    private sealed class RpcPeer : IRpcContext
    {
        private readonly RpcSystemRegistry _registry;

        public RpcPeer(RpcProxyRegistration[] proxies, RpcImplementationRegistration[] implementations)
        {
            _registry = new RpcSystemRegistry(NullLogger<RpcSystemRegistry>.Instance, proxies, implementations);
            Link = new LinkConnection(_registry, Logger, this, "mux", metrics: null, instrumentation: null);
            Link.Closed += info => _ = Link.CloseAsync(); // As LinkServer and LinkClient do.
        }

        public LinkConnection Link { get; }
        public IStreamHandler StreamHandler => Link;
        public ILogger Logger => NullLogger.Instance;

        public T GetProxy<T>() where T : IRpcSystem => _registry.CreateProxy<T>(this);
    }

    private sealed class PingResponder(IRpcContext context) : ILatency
    {
        public void Ping(i64 timestamp) => context.GetProxy<ILatencyClient>().Pong(timestamp);
    }

    private sealed class PongReceiver(ChannelWriter<i64> replies) : ILatencyClient
    {
        public void Pong(i64 timestamp) => replies.TryWrite(timestamp);
    }

    private sealed class PingReceiver(TaskCompletionSource<i64> received) : ILatency
    {
        public void Ping(i64 timestamp) => received.TrySetResult(timestamp);
    }

    private sealed class MutablePayloadReceiver : IMutableRecordingRpc
    {
        public TaskCompletionSource<i32[]> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Update(Span<i32> values)
        {
            var snapshot = values.ToArray();
            values.Clear();
            Received.TrySetResult(snapshot);
        }
    }
}

[RpcSystem("tests.contract.mutable-recording", 1)]
public interface IMutableRecordingRpc : IRpcSystem
{
    void Update(Span<i32> values);
}
