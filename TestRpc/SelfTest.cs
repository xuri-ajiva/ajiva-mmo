using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Numerics;
using Common;
using Common.Ecs;
using Common.Networking;
using Common.Networking.AjivaQuic;
using Common.Networking.Rpc;
using Common.Rpc;
using Common.SpacialPartitioning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace TestRpc;

[RpcSystem("selftest.echo", 1)]
public interface IEchoSystem : IRpcSystem
{
    void Echo(i32 sequence, string text);
    void Big(u8[] data, i64 checksum);
    void Throw(i32 sequence);
    void WithContext(IRpcContext context, i32 value);
}

[RpcSystem("selftest.status", 1)]
public interface IStatusSystem : IRpcSystem
{
    void Status(string text);
}

[RpcSystem("selftest.reply", 1)]
public interface IEchoReplySystem : IRpcSystem
{
    void Reply(i32 sequence, string text);
}

/// <summary>Registered as a proxy on the client only; the server never implements it.</summary>
[RpcSystem("selftest.missing", 1)]
public interface IMissingSystem : IRpcSystem
{
    void Nothing();
}

public sealed class Recorder
{
    public readonly ConcurrentQueue<string> Statuses = new();
    public readonly ConcurrentQueue<i32> Replies = new();
    public i32 EchoCount;
    public i32 OutOfOrder;
    public i32 LastSequence;
    public i32 ContextValue;
    public bool ContextWasSet;
    public i64 BigChecksum = -1;
    public i32 Connected, Disconnected, Failed;
    public readonly ConcurrentQueue<QDisconnectInfo> ServerSideReasons = new();
}

/// <summary>One class implementing two RPC systems.</summary>
public sealed class ServerSide(Recorder recorder) : IEchoSystem, IStatusSystem
{
    public void Echo(i32 sequence, string text)
    {
        if (sequence != recorder.LastSequence + 1 && sequence != 1)
            Interlocked.Increment(ref recorder.OutOfOrder);
        recorder.LastSequence = sequence;
        Interlocked.Increment(ref recorder.EchoCount);
        if (text == "reply")
            this.GetProxy<IEchoReplySystem>().Reply(sequence, text);
    }

    public void Big(u8[] data, i64 checksum) => recorder.BigChecksum = Checksum(data) == checksum ? checksum : -2;

    public void Throw(i32 sequence) => throw new InvalidOperationException($"handler failure {sequence} (expected by the self-test)");

    public void WithContext(IRpcContext context, i32 value)
    {
        recorder.ContextWasSet = context is QServerConnection;
        recorder.ContextValue = value;
    }

    public void Status(string text) => recorder.Statuses.Enqueue(text);

    public static i64 Checksum(u8[] data)
    {
        i64 sum = 0;
        for (var i = 0; i < data.Length; i++) sum = sum * 31 + data[i];
        return sum;
    }
}

public sealed class ClientSide(Recorder recorder) : IEchoReplySystem
{
    public void Reply(i32 sequence, string text) => recorder.Replies.Enqueue(sequence);
}

internal sealed class RecordingListener(Recorder recorder) : QServerEventListener
{
    public void OnClientConnected(QuicListener server, QServerConnection connection)
        => Interlocked.Increment(ref recorder.Connected);

    public void OnClientDisconnected(QServerConnection connection)
    {
        if (connection.LastDisconnect is { } info) recorder.ServerSideReasons.Enqueue(info);
        Interlocked.Increment(ref recorder.Disconnected);
    }

    public void OnConnectionFailed(QuicListener server, IPEndPoint? connection, Exception exception)
        => Interlocked.Increment(ref recorder.Failed);
}

/// <summary>Automated end-to-end checks over real QUIC on loopback. Run with <c>--selftest</c>.</summary>
public static class SelfTest
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(4);
    private static i32 _failures;

    private static ServiceProvider ServerServices(Recorder recorder) => new ServiceCollection()
        .AddLogging(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning))
        .AddSingleton(recorder)
        .AddAsRpcSystem<IEchoSystem, ServerSide>()
        .AddAsRpcSystem<IStatusSystem, ServerSide>()
        .AddAsRpcSystem<IPingPongSystem, PingPongImple>()
        .AddEchoReplySystemProxy()
        .AddSingleton<RpcSystemRegistry>()
        .AddSingleton<QFactory>()
        .BuildServiceProvider();

    private static ServiceProvider ClientServices(Recorder recorder) => new ServiceCollection()
        .AddLogging(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning))
        .AddSingleton(recorder)
        .AddEchoSystemProxy()
        .AddStatusSystemProxy()
        .AddPingPongSystemProxy()
        .AddMissingSystemProxy()
        .AddAsRpcSystem<IEchoReplySystem, ClientSide>()
        .AddSingleton<RpcSystemRegistry>()
        .AddSingleton<QFactory>()
        .BuildServiceProvider();

    public static async Task<i32> RunAsync()
    {
        QFactory.IdleTimeout = IdleTimeout;
        var serverRecorder = new Recorder();
        var clientRecorder = new Recorder();
        await using var serverProvider = ServerServices(serverRecorder);
        await using var clientProvider = ClientServices(clientRecorder);

        var server = serverProvider.GetRequiredService<QFactory>().CreateServer(new IPEndPoint(IPAddress.Loopback, 0));
        server.Start(new RecordingListener(serverRecorder));
        await server.WaitForReady();
        var port = server.LocalEndPoint!.Port;
        Console.WriteLine($"Self-test server on port {port}");

        var client = clientProvider.GetRequiredService<QFactory>().CreateClient(new IPEndPoint(IPAddress.Loopback, port));
        var clientDisconnects = new ConcurrentQueue<QDisconnectInfo>();
        client.Disconnected += (_, info) => clientDisconnects.Enqueue(info);
        client.HandlePacketsAsync();
        await client.ConnectAsync(new Instrumentation("", ""));

        var echo = client.GetProxy<IEchoSystem>();
        var status = client.GetProxy<IStatusSystem>();

        // Basics
        echo.Echo(1, "reply");
        await Check("call and reply round trip", () => clientRecorder.Replies.Contains(1));
        await Check("server reports the client as connected", () => serverRecorder.Connected == 1);

        status.Status("two systems, one class");
        await Check("one class serves two RPC systems", () => serverRecorder.Statuses.Contains("two systems, one class"));

        echo.WithContext(null!, 42);
        await Check("proxy ignores the IRpcContext argument; implementation gets its connection",
            () => serverRecorder.ContextValue == 42 && serverRecorder.ContextWasSet);

        echo.Throw(2);
        echo.Echo(3, "reply");
        await Check("a throwing handler does not break the connection", () => clientRecorder.Replies.Contains(3));

        var big = new u8[20 * 1024 * 1024];
        new Random(7).NextBytes(big);
        var checksum = ServerSide.Checksum(big);
        echo.Big(big, checksum);
        await Check("20 MB payload arrives intact", () => serverRecorder.BigChecksum == checksum, TimeSpan.FromSeconds(20));

        client.GetProxy<IPingPongSystem>().Test("TestData", "String value", 42, 1234567890123456789, 3.14f, 2.71828,
            true, 12345.6789m, [1, 2, 3, 4, 5], new Dictionary<string, i32> { { "one", 1 }, { "two", 2 } },
            ["apple", "banana", "cherry"], [1, 2, 3, 4, 5], [5, 4, 3, 2, 1],
            new Memory<EntityId>([new EntityId(1), new EntityId(2)]),
            new ReadOnlyMemory<Vector3?>([new Vector3(1, 2, 3), null]), ActivityTraceFlags.Recorded, Guid.NewGuid(),
            Packets.ServerType.EntryPoint, new NetEntId(123, new EntityId(23)), new Vector3(10, 20, 30),
            Quaternion.Identity, new Vector3(0.1f, 0.2f, 0.3f),
            PositionChunkData.QuantizeFor(new ChunkCoord(0, 0, 0, 0), new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1)),
                new Vector3(5, 10, 15)), ["asd"]);
        await Check("every supported parameter type round-trips", () => PingPongImple.TestCallsPassed == 1);

        var before = serverRecorder.EchoCount;
        var outOfOrderBefore = serverRecorder.OutOfOrder; // Echo(3) after Throw(2) above skipped a number
        for (var i = 1; i <= 20_000; i++)
            echo.Echo(i, "");
        await Check("20k calls arrive complete and in order",
            () => serverRecorder.EchoCount == before + 20_000 && serverRecorder.OutOfOrder == outOfOrderBefore,
            TimeSpan.FromSeconds(20),
            () => $"received {serverRecorder.EchoCount - before}, out of order {serverRecorder.OutOfOrder}, last {serverRecorder.LastSequence}");

        await CheckThrows<RpcSystemNotAvailableException>("calling a system the peer does not implement fails clearly",
            () => client.GetProxy<IMissingSystem>().Nothing());

        // Graceful client disconnect: the last call still arrives, both sides notice.
        status.Status("last words");
        await client.DisconnectAsync();
        await Check("call sent right before DisconnectAsync is delivered", () => serverRecorder.Statuses.Contains("last words"));
        await Check("server reports graceful client disconnect",
            () => serverRecorder.Disconnected == 1 && server.GetConnections().Count() == 0);
        await Check("client raised Disconnected (LocalClose)",
            () => clientDisconnects.Any(d => d.Reason == QDisconnectReason.LocalClose) && client.State == ConnectionState.Disconnected);
        await CheckThrows<RpcConnectionClosedException>("calls while disconnected throw RpcConnectionClosedException",
            () => echo.Echo(99, ""));

        // Reconnect with the same (cached) proxies.
        await client.ConnectAsync(new Instrumentation("", ""));
        echo.Echo(1, "reply");
        await Check("reconnect works and cached proxies are reused", () => clientRecorder.Replies.Count(r => r == 1) == 2);

        // Server kicks the client.
        await server.GetConnections().Single().DisconnectAsync(QCloseCodes.Kicked);
        await Check("kicked client sees RemoteClose with the kick code",
            () => clientDisconnects.Any(d => d is { Reason: QDisconnectReason.RemoteClose, ErrorCode: QCloseCodes.Kicked }) &&
                   client.State == ConnectionState.Disconnected);
        await Check("server reports the kicked client once", () => serverRecorder.Disconnected == 2);

        // A client process that dies without closing is detected by the idle timeout.
        var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--selftest-child {port}")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        await Check("child client connected", () => serverRecorder.Connected == 3, TimeSpan.FromSeconds(15));
        var killedAt = Stopwatch.StartNew();
        child.Kill(entireProcessTree: true);
        await Check($"killed client detected within idle timeout ({IdleTimeout.TotalSeconds:0}s)",
            () => serverRecorder.Disconnected == 3, IdleTimeout * 3);
        Console.WriteLine($"      detected after {killedAt.Elapsed.TotalSeconds:F1}s as {serverRecorder.ServerSideReasons.LastOrDefault()}");
        await Check("dead connection removed from GetConnections()", () => !server.GetConnections().Any());

        // Server shutdown tells connected clients.
        await client.ConnectAsync(new Instrumentation("", ""));
        await Check("client reconnected again", () => serverRecorder.Connected == 4);
        await server.DisposeAsync();
        await Check("server shutdown reaches the client as RemoteClose (ServerShutdown)",
            () => clientDisconnects.Any(d => d is { Reason: QDisconnectReason.RemoteClose, ErrorCode: QCloseCodes.ServerShutdown }));
        await Check("server reports every client disconnected on shutdown", () => serverRecorder.Disconnected == 4);

        await client.DisposeAsync();

        Console.WriteLine(_failures == 0 ? "SELF-TEST PASSED" : $"SELF-TEST FAILED ({_failures} checks)");
        return _failures == 0 ? 0 : 1;
    }

    public static async Task<i32> RunChildAsync(i32 port)
    {
        QFactory.IdleTimeout = IdleTimeout;
        await using var provider = ClientServices(new Recorder());
        var client = provider.GetRequiredService<QFactory>().CreateClient(new IPEndPoint(IPAddress.Loopback, port));
        await client.ConnectAsync(new Instrumentation("", ""));
        client.HandlePacketsAsync();
        await Task.Delay(Timeout.Infinite); // killed by the parent
        return 0;
    }

    private static async Task Check(string name, Func<bool> condition, TimeSpan? timeout = null,
        Func<string>? describe = null)
    {
        var sw = Stopwatch.StartNew();
        var limit = timeout ?? TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (sw.Elapsed > limit)
            {
                _failures++;
                Console.WriteLine($"FAIL  {name}{(describe is null ? "" : $" ({describe()})")}");
                return;
            }

            await Task.Delay(20);
        }

        Console.WriteLine($"PASS  {name}");
    }

    private static Task CheckThrows<TException>(string name, Action action) where TException : Exception
    {
        try
        {
            action();
            _failures++;
            Console.WriteLine($"FAIL  {name} (no exception)");
        }
        catch (TException)
        {
            Console.WriteLine($"PASS  {name}");
        }
        catch (Exception e)
        {
            _failures++;
            Console.WriteLine($"FAIL  {name} ({e.GetType().Name}: {e.Message})");
        }

        return Task.CompletedTask;
    }
}
