using System.Net;
using Common.Networking.Link;
using Common.Networking.Link.Auth;
using Common.Networking.Link.Mux;
using Common.Networking.Rpc;
using Xunit;

namespace Common.Tests.Networking;

/// <summary><see cref="LinkConnection.HoldSends"/>: a tick's calls leave together at its end.</summary>
public sealed class LinkSendHoldTests
{
    private readonly IRpcSystemDescriptor _polled = RpcSystemDescriptors.Get<IPolledCalls>();
    private readonly IRpcSystemDescriptor _arrival = RpcSystemDescriptors.Get<IArrivalCalls>();
    private readonly IRpcSystemDescriptor _second = RpcSystemDescriptors.Get<ISecondPolledCalls>();

    [Fact]
    public async Task Held_calls_of_all_systems_leave_in_one_write_on_the_calling_thread()
    {
        await using var pair = await Pair.ConnectAsync([_polled, _second]);
        pair.Client.Link.HoldSends();
        pair.Client.GetProxy<IPolledCalls>().Call(1);
        pair.Client.GetProxy<ISecondPolledCalls>().Call(2);
        pair.Client.GetProxy<IPolledCalls>().Call(3);
        await Task.Delay(100, pair.Token);
        Assert.Empty(pair.Receiver.Seen);

        var writes = pair.Counted.Threads.Count;
        pair.Client.Link.SendHeld();
        Assert.Equal([Environment.CurrentManagedThreadId], pair.Counted.Threads.Skip(writes)); // before SendHeld returned

        Assert.Equal([1, 2, 3], (await pair.Receiver.TakeAsync(3, pair.Token)).Order());
    }

    [Fact]
    public async Task Systems_dispatched_on_arrival_are_not_held()
    {
        await using var pair = await Pair.ConnectAsync([_polled, _arrival]);
        pair.Client.Link.HoldSends();
        pair.Client.GetProxy<IPolledCalls>().Call(1);
        pair.Client.GetProxy<IArrivalCalls>().Call(2);

        Assert.Equal([2], await pair.Receiver.TakeAsync(1, pair.Token));
        pair.Client.Link.SendHeld();
        Assert.Equal([2, 1], await pair.Receiver.TakeAsync(2, pair.Token));
    }

    [Fact]
    public async Task Calls_after_the_hold_go_out_by_themselves()
    {
        await using var pair = await Pair.ConnectAsync([_polled]);
        pair.Client.Link.HoldSends();
        pair.Client.Link.SendHeld();
        pair.Client.GetProxy<IPolledCalls>().Call(1);
        Assert.Equal([1], await pair.Receiver.TakeAsync(1, pair.Token));
    }

    [Fact]
    public async Task Closing_a_held_connection_still_sends_what_waited()
    {
        await using var pair = await Pair.ConnectAsync([_polled]);
        pair.Client.Link.HoldSends();
        pair.Client.GetProxy<IPolledCalls>().Call(1);
        await pair.Client.Link.CloseAsync();
        Assert.Equal([1], await pair.Receiver.TakeAsync(1, pair.Token));
        pair.Client.Link.SendHeld(); // the tick ends as usual
    }

    /// <summary>No call may be left behind or change places while other threads call and the hold comes and goes.</summary>
    [Fact]
    public async Task Calls_from_other_threads_arrive_complete_and_in_order()
    {
        const i32 calls = 20_000;
        await using var pair = await Pair.ConnectAsync([_polled]);
        var caller = Task.Run(() =>
        {
            var proxy = pair.Client.GetProxy<IPolledCalls>();
            for (var i = 0; i < calls; i++) proxy.Call(i);
        }, pair.Token);
        while (!caller.IsCompleted)
        {
            pair.Client.Link.HoldSends();
            Thread.SpinWait(200);
            pair.Client.Link.SendHeld();
        }

        await caller;
        Assert.Equal(Enumerable.Range(0, calls), await pair.Receiver.TakeAsync(calls, pair.Token));
    }

    private sealed class Pair : IAsyncDisposable
    {
        private readonly CancellationTokenSource _deadline = LinkTestPeer.TestDeadline();
        private LinkTestPeer _server = null!;

        public LinkTestPeer Client { get; private set; } = null!;
        public CountingDuplex Counted { get; private set; } = null!;
        public Receiver Receiver { get; } = new();
        public CancellationToken Token => _deadline.Token;

        public static async Task<Pair> ConnectAsync(IRpcSystemDescriptor[] systems)
        {
            var pair = new Pair { _server = new LinkTestPeer([], []) };
            pair.Client = new LinkTestPeer([.. systems.Select(s => new RpcProxyRegistration(s))], []);
            var served = new LinkServedSystems();
            foreach (var system in systems) served.AddPerConnection(system, LinkRole.Public, gated: false, _ => pair.Receiver);
            var (ours, theirs) = LinkMuxConnectionTests.DuplexPipe.CreatePair();
            pair.Counted = new CountingDuplex(ours);
            var timeout = TimeSpan.FromSeconds(30);
            await Task.WhenAll(
                pair.Client.Link.InitClientAsync(new LinkMuxConnection(pair.Counted, isClient: true, timeout), null, pair.Token),
                pair._server.Link.InitServerAsync(new LinkMuxConnection(theirs, isClient: false, timeout),
                    new(served, new(), LinkAccessPolicy.TrustTokens, new NoLinkTokenValidator()), pair.Token));
            pair._server.Link.PollContinuously(pair._server);
            return pair;
        }

        public async ValueTask DisposeAsync()
        {
            await Client.Link.DisposeAsync();
            await _server.Link.DisposeAsync();
            _deadline.Dispose();
        }
    }

    /// <summary>Notes on which thread each write to the byte stream was made.</summary>
    private sealed class CountingDuplex(LinkDuplexStream inner) : LinkDuplexStream
    {
        private readonly CountingStream _stream = new(inner.Stream);

        public List<i32> Threads => _stream.Threads;
        public override Stream Stream => _stream;
        public override IPEndPoint? LocalEndPoint => inner.LocalEndPoint;
        public override IPEndPoint? RemoteEndPoint => inner.RemoteEndPoint;
        public override ValueTask ShutdownSendAsync() => inner.ShutdownSendAsync();
        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class CountingStream(Stream inner) : Stream
    {
        private readonly List<i32> _threads = [];

        public List<i32> Threads
        {
            get
            {
                lock (_threads) return [.. _threads];
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<u8> buffer, CancellationToken token = default)
        {
            lock (_threads) _threads.Add(Environment.CurrentManagedThreadId);
            return inner.WriteAsync(buffer, token);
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
