using Engine.Common.Core;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.Networking.Transport.Quic;
using Engine.Common.Core.Networking.Transport.Tcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tests.Common.Networking;

[RpcSystem("tests.regression.bulk", 1)]
public interface IBulkReceiver : IRpcSystem
{
    void Push(ReadOnlySpan<u8> payload);
    void Seq(i32 value);
}

public sealed class LinkRegressionTests
{
    [Fact(Timeout = 20_000)]
    public async Task Closed_connections_are_collected_on_continuous_server()
    {
        var token = TestContext.Current.CancellationToken;
        var services = BuildServices(new BulkImpl());
        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<LinkEndpointFactory>();
        var instrumentation = provider.GetRequiredService<Instrumentation>();

        await using var server = factory.CreateServer(new IPEndPoint(IPAddress.Loopback, 0), TcpTransport.PlainScheme)
            .Serve<IBulkReceiver>(LinkRole.Public);
        var tracker = new WeakTracker();
        server.Start(tracker);
        await server.WaitForReady();

        var address = $"tcp://127.0.0.1:{server.LocalEndPoint!.Port}";
        const i32 count = 20;
        for (var i = 0; i < count; i++)
            await ConnectAndCloseOneAsync(factory, instrumentation, address, i, token);

        var deadline = Stopwatch.StartNew();
        // A client that is gone before the server has reported it is never reported.
        while ((tracker.Disconnected < tracker.Connected || server.GetConnections().Any()) && deadline.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(20, token);
        Assert.Equal(tracker.Connected, tracker.Disconnected);
        Assert.InRange(tracker.Connected, count / 2, count);

        // Give ReleaseAsync / DisposeAsync a moment, then force full GC.
        for (var attempt = 0; attempt < 20; attempt++)
        {
            await Task.Delay(50, token);
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            if (tracker.AliveCount() == 0) break;
        }

        Assert.Equal(0, tracker.AliveCount());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ConnectAndCloseOneAsync(LinkEndpointFactory factory, Instrumentation instrumentation,
        string address, i32 seq, CancellationToken token)
    {
        await using var client = factory.CreateClient();
        await client.ConnectAsync(instrumentation, address, token);
        client.GetProxy<IBulkReceiver>().Seq(seq);
        await client.DisconnectAsync();
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closing_tcp_connection_with_unread_backlog_above_pause_threshold_does_not_hang(bool continuous)
    {
        var token = TestContext.Current.CancellationToken;
        var impl = new BulkImpl();
        var services = BuildServices(impl);
        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<LinkEndpointFactory>();
        var instrumentation = provider.GetRequiredService<Instrumentation>();

        await using var server = factory.CreateServer(new IPEndPoint(IPAddress.Loopback, 0), TcpTransport.PlainScheme)
            .Serve<IBulkReceiver>(LinkRole.Public);
        if (!continuous) server.UseManualPacketHandling();
        var connected = new TaskCompletionSource<LinkServerConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Start(new FirstConnectionListener(connected));
        await server.WaitForReady();

        await using var client = factory.CreateClient();
        await client.ConnectAsync(instrumentation, $"tcp://127.0.0.1:{server.LocalEndPoint!.Port}", token);
        var serverConn = await connected.Task.WaitAsync(token);

        // Push > 2 MB of unread data (well past LinkMuxStream's 1 MB IncomingPauseThreshold).
        // In manual mode we never call HandlePackets(); in continuous mode, block the handler briefly so the pipe fills.
        var blockHandler = new ManualResetEventSlim(!continuous);
        if (continuous) impl.BlockOnPush = blockHandler;

        var chunk = new u8[64 * 1024];
        var proxy = client.GetProxy<IBulkReceiver>();
        for (var i = 0; i < 40; i++) // 2.5 MB
            proxy.Push(chunk);

        // Let the TCP reader fill past the 1 MB pause threshold.
        await Task.Delay(250, token);

        if (continuous) blockHandler.Set();

        var watch = Stopwatch.StartNew();
        await serverConn.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(6), token);
        await serverConn.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(6), token);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(6), $"Close took {watch.Elapsed.TotalSeconds:F1}s");
    }

    [Theory(Timeout = 20_000)]
    [InlineData(TcpTransport.PlainScheme)]
    [InlineData(QuicTransport.SchemeName)]
    public async Task Send_batching_delivers_all_messages_in_order(string scheme)
    {
        var token = TestContext.Current.CancellationToken;
        var clientImpl = new BulkImpl();
        var serverServices = BuildServices(new BulkImpl());
        await using var serverProvider = serverServices.BuildServiceProvider();
        var clientServices = BuildServices(clientImpl);
        await using var clientProvider = clientServices.BuildServiceProvider();

        var serverFactory = serverProvider.GetRequiredService<LinkEndpointFactory>();
        var clientFactory = clientProvider.GetRequiredService<LinkEndpointFactory>();
        var instrumentation = clientProvider.GetRequiredService<Instrumentation>();

        await using var server = serverFactory.CreateServer(new IPEndPoint(IPAddress.Loopback, 0), scheme)
            .Calls<IBulkReceiver>(LinkRole.Public);
        server.UseManualPacketHandling();
        var connected = new TaskCompletionSource<LinkServerConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Start(new FirstConnectionListener(connected));
        await server.WaitForReady();

        await using var client = clientFactory.CreateClient();
        await client.ConnectAsync(instrumentation, $"{scheme}://127.0.0.1:{server.LocalEndPoint!.Port}", token);
        var serverConn = await connected.Task.WaitAsync(token);

        const i32 total = 200;
        var proxy = serverConn.GetProxy<IBulkReceiver>();
        for (var batch = 0; batch < 10; batch++)
        {
            server.BeginSendBatch();
            try
            {
                for (var i = 0; i < 20; i++)
                    proxy.Seq(batch * 20 + i);
            }
            finally
            {
                server.EndSendBatch();
            }
        }

        var deadline = Stopwatch.StartNew();
        while (clientImpl.Received.Count < total && deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            client.HandlePackets();
            await Task.Delay(5, token);
        }

        Assert.Equal(Enumerable.Range(0, total).ToArray(), clientImpl.Received.ToArray());
    }

    private static ServiceCollection BuildServices(BulkImpl impl)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMetrics();
        services.AddSingleton(new Instrumentation("tests", "1.0"));
        services.AddSingleton<RpcSystemRegistry>();
        services.AddSingleton(impl);
        services.AddAsRpcSystem<IBulkReceiver, BulkImpl>();
        services.AddBulkReceiverProxy();
        services.AddLink(link => link
            .AddQuic()
            .AddTcp(TcpSecurity.Plain)
            .UseTokenKey(new string('0', 64)));
        return services;
    }

    private sealed class BulkImpl : IBulkReceiver
    {
        public readonly ConcurrentQueue<i32> Received = new();
        public ManualResetEventSlim? BlockOnPush;

        public void Push(ReadOnlySpan<u8> payload) => BlockOnPush?.Wait(TimeSpan.FromSeconds(5));
        public void Seq(i32 value) => Received.Enqueue(value);
    }

    private sealed class WeakTracker : QServerEventListener
    {
        private readonly ConcurrentBag<WeakReference<LinkServerConnection>> _refs = [];
        private i32 _disconnected;

        public i32 Connected => _refs.Count;
        public i32 Disconnected => Volatile.Read(ref _disconnected);

        public void OnClientConnected(LinkServer server, LinkServerConnection connection)
            => _refs.Add(new WeakReference<LinkServerConnection>(connection));

        public void OnClientDisconnected(LinkServerConnection connection)
            => Interlocked.Increment(ref _disconnected);

        public void OnConnectionFailed(LinkServer server, IPEndPoint? connection, Exception exception) { }

        public i32 AliveCount() => _refs.Count(r => r.TryGetTarget(out _));
    }

    private sealed class FirstConnectionListener(TaskCompletionSource<LinkServerConnection> tcs) : QServerEventListener
    {
        public void OnClientConnected(LinkServer server, LinkServerConnection connection) => tcs.TrySetResult(connection);
        public void OnClientDisconnected(LinkServerConnection connection) { }
        public void OnConnectionFailed(LinkServer server, IPEndPoint? connection, Exception exception) => tcs.TrySetException(exception);
    }
}
