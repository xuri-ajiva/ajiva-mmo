using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Replay;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tests.Common.Networking;

[RpcSystem("tests.replay.world", 1)]
public interface IReplayWorld : IRpcSystem
{
    void Chunk(i32 id, ReadOnlySpan<i32> members);
}

[RpcSystem("tests.replay.answer", 1)]
public interface IReplayAnswer : IRpcSystem
{
    void Ack(i32 id);
}

/// <summary>Records every call and answers each one back to its caller.</summary>
public sealed class ReplayWorld : IReplayWorld
{
    public List<(string Caller, i32 Id, i32[] Members)> Calls { get; } = [];

    public void Chunk(i32 id, ReadOnlySpan<i32> members)
    {
        Calls.Add((RpcContext.Current.ToString()!, id, members.ToArray()));
        this.GetProxy<IReplayAnswer>().Ack(id);
    }
}

public class LinkReplayTests
{
    /// <summary>A connection whose proxies write into <see cref="Outbound"/>, recorded like a live one.</summary>
    private sealed class RecordingContext(RpcSystemRegistry registry, LinkRecordingTarget target) : IRpcContext, IStreamHandler
    {
        public IStreamHandler StreamHandler => this;
        public Microsoft.Extensions.Logging.ILogger Logger => NullLogger.Instance;
        public T GetProxy<T>() where T : IRpcSystem => registry.CreateProxy<T>(this);

        public IRpcOutbound GetStreamFor<T>() where T : IRpcSystem
            => new RecordingOutbound(new Discard(), target, RpcSystemDescriptors.Get<T>().SystemSignature);

        public i64 SendBufferedBytes => 0;
        public void Poll(IRpcContext context) { }
        public void PollContinuously(IRpcContext context) { }

        private sealed class Discard : IRpcOutbound
        {
            public void WriteMessage(u16 methodId, scoped ref SerializedMessage message) { }
            public void WriteMessages(ReadOnlySpan<RpcCall> calls) { }
        }
    }

    private static RpcSystemRegistry Registry(ReplayWorld world) => new(NullLogger<RpcSystemRegistry>.Instance,
        [new RpcProxyRegistration(RpcSystemDescriptors.Get<IReplayWorld>()),
         new RpcProxyRegistration(RpcSystemDescriptors.Get<IReplayAnswer>())],
        [new RpcImplementationRegistration(RpcSystemDescriptors.Get<IReplayWorld>(), world)]);

    /// <summary>
    /// Plays the role of a live client: the server's calls arrive (recorded as received, as LinkConnection does
    /// before dispatch), and the client sends one call (recorded through the outbound wrapper).
    /// </summary>
    private static async Task<MemoryStream> RecordAsync(RpcSystemRegistry registry, TimeSpan pauseBeforeLast = default)
    {
        var buffer = new MemoryStream();
        var recorder = new LinkRecorder(buffer, ownsOutput: false);
        var gateway = recorder.AddConnection("gateway");
        var game = recorder.AddConnection("game-1");
        var world = RpcSystemDescriptors.Get<IReplayWorld>().SystemSignature;

        var first = Call<IReplayWorld>(registry, p => p.Chunk(1, [10, 11]));
        recorder.RecordReceived(game, world, first.MethodId, first.Bytes);
        recorder.RecordReceived(gateway, "tests.replay.other_v1+Old()", 1, []);
        new RecordingContext(registry, new LinkRecordingTarget(recorder, game)).GetProxy<IReplayAnswer>().Ack(99);
        if (pauseBeforeLast > TimeSpan.Zero)
            await Task.Delay(pauseBeforeLast, TestContext.Current.CancellationToken);
        var last = Call<IReplayWorld>(registry, p => p.Chunk(2, []));
        recorder.RecordReceived(game, world, last.MethodId, last.Bytes);

        await recorder.DisposeAsync();
        buffer.Position = 0;
        return buffer;
    }

    private static u8[] Ack(RpcSystemRegistry registry, i32 id) => Call<IReplayAnswer>(registry, p => p.Ack(id)).Bytes;

    /// <summary>The method id and bytes a proxy writes for one call.</summary>
    private static (u16 MethodId, u8[] Bytes) Call<T>(RpcSystemRegistry registry, Action<T> call) where T : IRpcSystem
    {
        var capture = new CaptureContext(registry);
        call(capture.GetProxy<T>());
        return (capture.MethodId, capture.Bytes ?? throw new InvalidOperationException("The call wrote nothing."));
    }

    private sealed class CaptureContext(RpcSystemRegistry registry) : IRpcContext, IStreamHandler, IRpcOutbound
    {
        public u8[]? Bytes;
        public u16 MethodId;
        public IStreamHandler StreamHandler => this;
        public Microsoft.Extensions.Logging.ILogger Logger => NullLogger.Instance;
        public T GetProxy<T>() where T : IRpcSystem => registry.CreateProxy<T>(this);
        public IRpcOutbound GetStreamFor<T>() where T : IRpcSystem => this;
        public i64 SendBufferedBytes => 0;
        public void Poll(IRpcContext context) { }
        public void PollContinuously(IRpcContext context) { }

        public void WriteMessage(u16 methodId, scoped ref SerializedMessage message)
        {
            var bytes = new List<u8>();
            foreach (var memory in message)
                bytes.AddRange(memory.ToArray());
            Bytes = [.. bytes];
            MethodId = methodId;
        }

        public void WriteMessages(ReadOnlySpan<RpcCall> calls) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_recording_replays_into_the_implementations_in_order_with_its_connections_as_callers()
    {
        var world = new ReplayWorld();
        var registry = Registry(world);
        var replay = LinkReplay.Load(await RecordAsync(registry), registry, NullLogger.Instance);

        Assert.Equal(["gateway", "game-1"], replay.Connections.Select(c => c.Label));
        Assert.Equal(4, replay.Recorded.Count);
        Assert.Equal(2, replay.DispatchCount);

        replay.Start(realTime: false);
        Assert.Equal(2, replay.Poll());

        Assert.True(replay.Completed);
        Assert.Equal([1, 2], world.Calls.Select(c => c.Id));
        Assert.Equal([10, 11], world.Calls[0].Members);
        Assert.All(world.Calls, c => Assert.Contains("game-1", c.Caller));
    }

    [Fact]
    public async Task Calls_made_back_during_a_replay_go_to_the_sink_and_match_the_recorded_ones()
    {
        var world = new ReplayWorld();
        var registry = Registry(world);
        var replay = LinkReplay.Load(await RecordAsync(registry), registry, NullLogger.Instance);
        var answer = RpcSystemDescriptors.Get<IReplayAnswer>().SystemSignature;

        replay.Start(realTime: false);
        replay.Poll();

        var recordedAck = Assert.Single(replay.Recorded, c => !c.Received);
        Assert.Equal((answer, 1), (recordedAck.SystemSignature, recordedAck.Connection));
        Assert.Equal(Ack(registry, 99), recordedAck.Payload);
        Assert.All(replay.Sent, s => Assert.Equal((answer, 1), (s.SystemSignature, s.Connection)));
        Assert.Equal([Ack(registry, 1), Ack(registry, 2)], replay.Sent.Select(s => s.Payload));
    }

    [Fact]
    public async Task Systems_this_build_does_not_implement_are_skipped()
    {
        var registry = Registry(new ReplayWorld());
        var replay = LinkReplay.Load(await RecordAsync(registry), registry, NullLogger.Instance);

        Assert.Equal(["tests.replay.other_v1+Old()"], replay.SkippedSystems);
    }

    [Fact]
    public async Task In_real_time_a_call_waits_for_its_recorded_time()
    {
        var world = new ReplayWorld();
        var registry = Registry(world);
        var replay = LinkReplay.Load(await RecordAsync(registry, TimeSpan.FromMilliseconds(300)), registry,
            NullLogger.Instance);

        replay.Start(realTime: true);
        replay.Poll();

        Assert.Equal([1], world.Calls.Select(c => c.Id));
        Assert.False(replay.Completed);
        Assert.True(replay.NextCallIn > TimeSpan.Zero);
    }

    [Fact]
    public void Something_that_is_not_a_recording_is_rejected()
    {
        var registry = Registry(new ReplayWorld());

        Assert.Throws<InvalidDataException>(() =>
            LinkReplay.Load(new MemoryStream("NOPE\u0001\u0000"u8.ToArray()), registry, NullLogger.Instance));
        Assert.Throws<InvalidDataException>(() =>
            LinkReplay.Load(new MemoryStream([.. "AJRP"u8, 99, 0]), registry, NullLogger.Instance));
    }
}
