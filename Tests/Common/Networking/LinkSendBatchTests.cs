using System.Net;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Link.Mux;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Networking.Transport.Tcp;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.Systems;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Tests.Common.Networking;

/// <summary><see cref="LinkServer.BeginSendBatch"/>: a tick's calls leave together at its end, sent by background threads.</summary>
public sealed class LinkSendBatchTests : IAsyncLifetime
{
    private readonly CancellationTokenSource _deadline = LinkTestPeer.TestDeadline();
    private readonly LoopThreads _loop = new(4);
    private readonly List<Client> _clients = [];
    private ServiceProvider _services = null!;
    private LinkServer _server = null!;

    private CancellationToken Token => _deadline.Token;

    public ValueTask InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMetrics();
        services.AddSingleton<RpcSystemRegistry>();
        services.AddPolledCallsProxy();
        services.AddSecondPolledCallsProxy();
        services.AddArrivalCallsProxy();
        services.AddBulkReceiverProxy();
        services.AddLink(link => link.AddTcp(TcpSecurity.Plain).UseTokenKey(new string('0', 64)));
        _services = services.BuildServiceProvider();
        // Never listens: the tests hand it connections that they can look into.
        _server = _services.GetRequiredService<LinkEndpointFactory>()
            .CreateServer(new IPEndPoint(IPAddress.Loopback, 0), TcpTransport.PlainScheme)
            .Serve<IArrivalCalls>(LinkRole.Public, connection => new Echo(connection))
            .Calls<IPolledCalls>(LinkRole.Public)
            .Calls<ISecondPolledCalls>(LinkRole.Public)
            .Calls<IArrivalCalls>(LinkRole.Public)
            .Calls<IBulkReceiver>(LinkRole.Public);
        _server.UseManualPacketHandling();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_batch_leaves_in_one_write_also_with_the_calls_of_the_ticks_helpers()
    {
        var client = await ConnectAsync();
        var writes = client.Wire.Writes;
        await Tick(() =>
        {
            client.Proxy<IPolledCalls>().Call(1);
            client.Proxy<ISecondPolledCalls>().Call(2);
            _loop.For(100, i => client.Proxy<IPolledCalls>().Call(100 + i));
            Thread.Sleep(50);
            Assert.Equal(writes, client.Wire.Writes);
        });

        var seen = await client.Calls.TakeAsync(102, Token);
        Assert.Equal([1, 2, .. Enumerable.Range(100, 100)], seen.Order());
        Assert.Equal(writes + 1, client.Wire.Writes);
    }

    [Fact]
    public async Task A_ping_is_answered_while_a_batch_is_held()
    {
        var client = await ConnectAsync();
        await Tick(() =>
        {
            client.Peer.GetProxy<IArrivalCalls>().Call(7);
            Assert.True(client.Calls.Any.Wait(TimeSpan.FromSeconds(5), Token));
        });
        Assert.Equal([7], client.Calls.Seen);
    }

    [Fact]
    public async Task A_client_that_does_not_read_holds_up_nobody()
    {
        var (stuck, other) = (await ConnectAsync(), await ConnectAsync());
        stuck.Wire.Pause();
        for (var tick = 0; tick < 5; tick++)
        {
            await Tick(() =>
            {
                stuck.Proxy<IPolledCalls>().Call(tick);
                other.Proxy<IPolledCalls>().Call(tick);
            });
        }

        Assert.Equal([0, 1, 2, 3, 4], await other.Calls.TakeAsync(5, Token));
        Assert.Empty(stuck.Calls.Seen);
        stuck.Wire.Resume();
        Assert.Equal([0, 1, 2, 3, 4], await stuck.Calls.TakeAsync(5, Token));
    }

    /// <summary>A small call passes a big one of another system, but never one of its own, and nor does the end.</summary>
    [Fact]
    public async Task Small_calls_overtake_big_ones_of_other_systems_only()
    {
        const i32 big = 40 * 16 * 1024;
        var client = await ConnectAsync();
        client.Wire.Pause();
        var bulk = client.Proxy<IBulkReceiver>();
        bulk.Seq(1);
        bulk.Push(new u8[big]);
        bulk.Seq(2);
        client.Proxy<IPolledCalls>().Call(3);

        client.Wire.Allow(4);
        Assert.Equal([3], await client.Calls.TakeAsync(1, Token));
        Assert.Equal([1], await client.Bulk.TakeAsync(1, Token)); // of another system, so it may be dispatched after 3

        bulk.Seq(4);
        client.Wire.Resume();
        await client.Connection.DisconnectAsync();
        Assert.Equal([1, big, 2, 4], await client.Bulk.TakeAsync(4, Token));
    }

    [Fact]
    public async Task Closing_a_connection_still_sends_what_is_held()
    {
        var client = await ConnectAsync();
        await Tick(() =>
        {
            client.Proxy<IPolledCalls>().Call(1);
            client.Connection.DisconnectAsync().Wait(Token);
        });
        Assert.Equal([1], await client.Calls.TakeAsync(1, Token));
    }

    /// <summary>No call may be left behind or change places while ticks and other threads call at the same time.</summary>
    [Fact]
    public async Task Calls_from_ticks_and_other_threads_arrive_complete_and_in_order()
    {
        const i32 calls = 20_000;
        var client = await ConnectAsync();
        var caller = Task.Run(() =>
        {
            for (var i = 0; i < calls; i++) client.Proxy<IBulkReceiver>().Seq(i);
        }, Token);
        var held = 0;
        while (!caller.IsCompleted || held < 1000)
        {
            await Tick(() =>
            {
                for (var i = 0; i < 10; i++) client.Proxy<IPolledCalls>().Call(held++);
            });
        }

        await caller;
        Assert.Equal(Enumerable.Range(0, calls), await client.Bulk.TakeAsync(calls, Token));
        Assert.Equal(Enumerable.Range(0, held), await client.Calls.TakeAsync(held, Token));
    }

    /// <summary>Holding belongs to the thread, so a tick must not await.</summary>
    private Task Tick(Action calls) => Task.Run(() =>
    {
        _server.BeginSendBatch();
        try
        {
            calls();
        }
        finally
        {
            _server.EndSendBatch();
        }
    }, Token);

    private async Task<Client> ConnectAsync()
    {
        var (ours, theirs) = LinkMuxConnectionTests.DuplexPipe.CreatePair();
        var client = new Client(new Wire(ours));
        var before = _server.GetConnections().ToHashSet();
        var timeout = TimeSpan.FromSeconds(30);
        await Task.WhenAll(
            _server.AddConnectionAsync(new LinkMuxConnection(client.Wire, isClient: false, timeout)),
            client.Peer.Link.InitClientAsync(new LinkMuxConnection(theirs, isClient: true, timeout), null, Token));
        client.Peer.Link.PollContinuously(client.Peer);
        client.Connection = _server.GetConnections().Single(connection => !before.Contains(connection));
        _clients.Add(client);
        return client;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients) client.Wire.Resume();
        await _server.DisposeAsync();
        foreach (var client in _clients) await client.Peer.Link.DisposeAsync();
        await _services.DisposeAsync();
        _deadline.Dispose();
    }

    private sealed class Client
    {
        public Client(Wire wire)
        {
            Wire = wire;
            Peer = new LinkTestPeer([new(RpcSystemDescriptors.Get<IArrivalCalls>())],
            [
                new(RpcSystemDescriptors.Get<IPolledCalls>(), Calls), new(RpcSystemDescriptors.Get<ISecondPolledCalls>(), Calls),
                new(RpcSystemDescriptors.Get<IArrivalCalls>(), Calls), new(RpcSystemDescriptors.Get<IBulkReceiver>(), Bulk),
            ]);
        }

        public Wire Wire { get; }
        public LinkTestPeer Peer { get; }
        public LinkServerConnection Connection { get; set; } = null!;
        public Receiver Calls { get; } = new();

        /// <summary>Has the length of a push.</summary>
        public Receiver Bulk { get; } = new();

        public T Proxy<T>() where T : IRpcSystem => Connection.GetProxy<T>();
    }

    private sealed class Echo(LinkServerConnection connection) : IArrivalCalls
    {
        public void Call(i32 value) => connection.GetProxy<IArrivalCalls>().Call(value);
    }

    /// <summary>The server's end of a connection, which counts writes and can make them wait.</summary>
    private sealed class Wire(LinkDuplexStream inner) : LinkDuplexStream
    {
        private readonly GatedStream _stream = new(inner.Stream);

        public i32 Writes => _stream.Writes;
        public void Pause() => _stream.Paused = true;
        public void Allow(i32 writes) => _stream.Allowed.Release(writes);

        public void Resume()
        {
            _stream.Paused = false;
            _stream.Allowed.Release(1000);
        }

        public override Stream Stream => _stream;
        public override IPEndPoint? LocalEndPoint => inner.LocalEndPoint;
        public override IPEndPoint? RemoteEndPoint => inner.RemoteEndPoint;
        public override ValueTask ShutdownSendAsync() => inner.ShutdownSendAsync();
        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class GatedStream(Stream inner) : Stream
    {
        public readonly SemaphoreSlim Allowed = new(0);
        public volatile bool Paused;
        public i32 Writes;

        public override async ValueTask WriteAsync(ReadOnlyMemory<u8> buffer, CancellationToken token = default)
        {
            if (Paused) await Allowed.WaitAsync(token);
            Interlocked.Increment(ref Writes);
            await inner.WriteAsync(buffer, token);
        }

        public override ValueTask<i32> ReadAsync(Memory<u8> buffer, CancellationToken token = default) => inner.ReadAsync(buffer, token);
        public override Task FlushAsync(CancellationToken token) => inner.FlushAsync(token);
        public override void Flush() => inner.Flush();
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override i32 Read(u8[] buffer, i32 offset, i32 count) => throw new NotSupportedException();
        public override void Write(u8[] buffer, i32 offset, i32 count) => throw new NotSupportedException();
        public override i64 Length => throw new NotSupportedException();
        public override i64 Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override i64 Seek(i64 offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(i64 value) => throw new NotSupportedException();
    }
}

[RpcSystem("tests.dispatch.polled.second", 1)]
public interface ISecondPolledCalls : IRpcSystem
{
    void Call(i32 value);
}
