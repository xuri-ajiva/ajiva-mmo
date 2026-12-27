using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Numerics;
using System.Security.Cryptography;
using Engine.Common.Core;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Replay;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Networking.Transport.Quic;
using Engine.Common.Core.Networking.Transport.Tcp;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.SpacialPartitioning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tools.TestRpc;

[RpcSystem("selftest.echo", 1)]
public interface IEchoSystem : IRpcSystem
{
    void Echo(i32 sequence, string text);
    void Big(u8[] data, i64 checksum);
    void Throw(i32 sequence);
    void WithContext(i32 value);

    /// <summary><paramref name="pad"/> puts the span at an odd payload offset, so the view is read unaligned.</summary>
    void Vectors(u8 pad, ReadOnlySpan<Vector3> values);

    void Scratch(Span<i32> values);
}

/// <summary>Served per connection: every connection counts on its own.</summary>
[RpcSystem("selftest.counter", 1)]
public interface ICounterSystem : IRpcSystem
{
    void Add(i32 value);

    /// <summary>Replies the total on <see cref="IEchoReplySystem"/> and records <c>label:instance</c>.</summary>
    void Report(string label);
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

/// <summary>Implemented by the server process, but no listener serves it.</summary>
[RpcSystem("selftest.hidden", 1)]
public interface IHiddenSystem : IRpcSystem
{
    void Hidden(string text);
}

/// <summary>Served to <see cref="LinkRole.Management"/> only.</summary>
[RpcSystem("selftest.admin", 1)]
public interface IAdminSystem : IRpcSystem
{
    void Admin(string text);
}

/// <summary>Served to <see cref="LinkRole.Public"/> and <see cref="LinkRole.Management"/>, gated by a token grant.</summary>
[RpcSystem("selftest.debug", 1)]
public interface IDebugSystem : IRpcSystem
{
    void Debug(string text);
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
    public Vector3[]? Vectors;
    public i32[]? Scratch;
    public i32 SessionsDisposed;
    public i32 Connected, Disconnected, Failed;
    public readonly ConcurrentQueue<LinkDisconnectInfo> ServerSideReasons = new();
    public readonly ConcurrentQueue<string> AccessCalls = new();
}

public sealed class AccessSide(Recorder recorder) : IHiddenSystem, IAdminSystem, IDebugSystem
{
    public void Hidden(string text) => recorder.AccessCalls.Enqueue($"hidden:{text}");
    public void Admin(string text) => recorder.AccessCalls.Enqueue($"admin:{text}");
    public void Debug(string text) => recorder.AccessCalls.Enqueue($"debug:{text}");
}

/// <summary>One object per connection, behind two systems.</summary>
public sealed class CounterSession(Recorder recorder) : ICounterSystem, IStatusSystem, IDisposable
{
    private static i32 _instances;
    private readonly i32 _instance = Interlocked.Increment(ref _instances);
    private i32 _total;

    public void Add(i32 value) => _total += value;

    public void Report(string label)
    {
        recorder.Statuses.Enqueue($"{label}:{_instance}");
        this.GetProxy<IEchoReplySystem>().Reply(_total, label);
    }

    public void Status(string text) => recorder.Statuses.Enqueue($"{text}:{_instance}");

    public void Dispose() => Interlocked.Increment(ref recorder.SessionsDisposed);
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

    public void Vectors(u8 pad, ReadOnlySpan<Vector3> values) => recorder.Vectors = values.ToArray();

    public void WithContext(i32 value)
    {
        recorder.ContextWasSet = RpcContext.CurrentAs<LinkServerConnection>().Access.Roles != LinkRole.None;
        recorder.ContextValue = value;
    }

    public void Scratch(Span<i32> values)
    {
        recorder.Scratch = values.ToArray();
        values.Clear(); // only the discarded receive buffer changes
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
    public void OnClientConnected(LinkServer server, LinkServerConnection connection)
        => Interlocked.Increment(ref recorder.Connected);

    public void OnClientDisconnected(LinkServerConnection connection)
    {
        if (connection.LastDisconnect is { } info) recorder.ServerSideReasons.Enqueue(info);
        Interlocked.Increment(ref recorder.Disconnected);
    }

    public void OnConnectionFailed(LinkServer server, IPEndPoint? connection, Exception exception)
        => Interlocked.Increment(ref recorder.Failed);
}

/// <summary>
/// Automated end-to-end checks over a real transport on loopback. Run with <c>--selftest [scheme]</c>, where the scheme
/// is <c>quic</c> (default), <c>tcp</c>, <c>tcp+tls</c> or <c>ws</c>.
/// </summary>
public static class SelfTest
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(4);
    private static i32 _failures;
    private static string _scheme = QuicTransport.SchemeName;

    /// <summary>Shared by the self-test's server and clients, like the key Aspire hands to every process.</summary>
    private static readonly string TokenKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    /// <summary>Every scheme the self-test can run on.</summary>
    private static LinkBuilder AddTransports(LinkBuilder link) => link.AddQuic().AddTcp(TcpSecurity.Plain)
        .AddTcp(TcpSecurity.Tls).AddTransport(new SelfTestWebSocketTransport());

    private static ServiceProvider ServerServices(Recorder recorder) => new ServiceCollection()
        .AddLogging(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning))
        .AddSingleton(recorder)
        .AddAsRpcSystem<IEchoSystem, ServerSide>()
        .AddAsRpcSystem<IStatusSystem, ServerSide>()
        .AddAsRpcSystem<IPingPongSystem, PingPongImple>()
        .AddAsRpcSystem<IHiddenSystem, AccessSide>()
        .AddAsRpcSystem<IAdminSystem, AccessSide>()
        .AddAsRpcSystem<IDebugSystem, AccessSide>()
        .AddEchoReplySystemProxy()
        .AddSingleton<RpcSystemRegistry>()
        .AddLink(link => AddTransports(link).UseTokenKey(TokenKey))
        .BuildServiceProvider();

    private static ServiceProvider ClientServices(Recorder recorder) => new ServiceCollection()
        .AddLogging(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning))
        .AddSingleton(recorder)
        .AddEchoSystemProxy()
        .AddCounterSystemProxy()
        .AddStatusSystemProxy()
        .AddPingPongSystemProxy()
        .AddMissingSystemProxy()
        .AddHiddenSystemProxy()
        .AddAdminSystemProxy()
        .AddDebugSystemProxy()
        .AddAsRpcSystem<IEchoReplySystem, ClientSide>()
        .AddSingleton<RpcSystemRegistry>()
        .AddLink(link => AddTransports(link).UseTokenKey(TokenKey))
        .BuildServiceProvider();

    public static async Task<i32> RunAsync(string scheme)
    {
        _scheme = scheme;
        LinkConnection.IdleTimeout = IdleTimeout;
        var serverRecorder = new Recorder();
        var clientRecorder = new Recorder();
        await using var serverProvider = ServerServices(serverRecorder);
        await using var clientProvider = ClientServices(clientRecorder);

        var server = serverProvider.GetRequiredService<LinkEndpointFactory>().CreateServer(new IPEndPoint(IPAddress.Loopback, 0), _scheme)
            .Serve<IEchoSystem>(LinkRole.Public)
            .Serve<IStatusSystem>(LinkRole.Public)
            .Serve<IPingPongSystem>(LinkRole.Public)
            .Calls<IEchoReplySystem>(LinkRole.Public);
        server.Start(new RecordingListener(serverRecorder));
        await server.WaitForReady();
        var port = server.LocalEndPoint!.Port;
        Console.WriteLine($"Self-test server on {_scheme}://127.0.0.1:{port}");

        var client = clientProvider.GetRequiredService<LinkEndpointFactory>().CreateClient(Address(port));
        var clientDisconnects = new ConcurrentQueue<LinkDisconnectInfo>();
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

        echo.WithContext(42);
        await Check("a shared implementation reads its caller with RpcContext.CurrentAs<T>()",
            () => serverRecorder.ContextValue == 42 && serverRecorder.ContextWasSet);

        i32[] scratch = [1, -2, i32.MaxValue];
        echo.Scratch(scratch);
        await Check("Span<i32> arrives as a view, intact, and writing to it doesn't reach the sender",
            () => serverRecorder.Scratch is { } got && got.SequenceEqual([1, -2, i32.MaxValue]) && scratch[0] == 1);

        echo.Throw(2);
        echo.Echo(3, "reply");
        await Check("a throwing handler does not break the connection", () => clientRecorder.Replies.Contains(3));

        var big = new u8[20 * 1024 * 1024];
        new Random(7).NextBytes(big);
        var checksum = ServerSide.Checksum(big);
        echo.Big(big, checksum);
        await Check("20 MB payload arrives intact", () => serverRecorder.BigChecksum == checksum, TimeSpan.FromSeconds(20));

        Vector3[] vectors = [new(1, 2, 3), new(-4.5f, 5.25f, 6), new(f32.MaxValue, f32.Epsilon, 0)];
        echo.Vectors(7, vectors);
        await Check("ReadOnlySpan<Vector3> arrives as an unaligned view, intact",
            () => serverRecorder.Vectors is { } got && got.AsSpan().SequenceEqual(vectors));

        client.GetProxy<IPingPongSystem>().Test("TestData", "String value", 42, 1234567890123456789, 3.14f, 2.71828,
            true, 12345.6789m, [1, 2, 3, 4, 5], new Dictionary<string, i32> { { "one", 1 }, { "two", 2 } },
            ["apple", "banana", "cherry"], [1, 2, 3, 4, 5], [5, 4, 3, 2, 1],
            new Memory<EntityId>([new EntityId(1, 1), new EntityId(2, 1)]),
            new ReadOnlyMemory<Vector3?>([new Vector3(1, 2, 3), null]), ActivityTraceFlags.Recorded, Guid.NewGuid(),
            TestKind.EntryPoint, new NetEntId(123, new EntityId(23, 1)), new Vector3(10, 20, 30),
            Quaternion.Identity, new Vector3(0.1f, 0.2f, 0.3f),
            new PositionWire(20480, 40959, 61439), ["asd"]);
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
            () => clientDisconnects.Any(d => d.Reason == LinkDisconnectReason.LocalClose) && client.State == ConnectionState.Disconnected);
        await CheckThrows<RpcConnectionClosedException>("calls while disconnected throw RpcConnectionClosedException",
            () => echo.Echo(99, ""));

        // Reconnect with the same (cached) proxies.
        await client.ConnectAsync(new Instrumentation("", ""));
        echo.Echo(1, "reply");
        await Check("reconnect works and cached proxies are reused", () => clientRecorder.Replies.Count(r => r == 1) == 2);

        // Server kicks the client.
        await server.GetConnections().Single().DisconnectAsync(LinkCodes.Kicked);
        await Check("kicked client sees RemoteClose with the kick code",
            () => clientDisconnects.Any(d => d is { Reason: LinkDisconnectReason.RemoteClose, ErrorCode: LinkCodes.Kicked }) &&
                   client.State == ConnectionState.Disconnected);
        await Check("server reports the kicked client once", () => serverRecorder.Disconnected == 2);

        // A client process that dies without closing is detected by the idle timeout.
        var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--selftest-child {port} {_scheme}")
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

        await SlowConsumerAsync(server, port, serverRecorder);
        await ReadingConsumerAsync(server, client, clientRecorder);
        await AccessAsync(serverProvider, clientProvider, serverRecorder);
        await SessionsAsync(serverProvider, clientProvider, clientRecorder);
        await ReplayAsync(serverProvider);

        // Server shutdown tells connected clients.
        await Check("client reconnected again", () => serverRecorder.Connected == 5);
        await server.DisposeAsync();
        await Check("server shutdown reaches the client as RemoteClose (ServerShutdown)",
            () => clientDisconnects.Any(d => d is { Reason: LinkDisconnectReason.RemoteClose, ErrorCode: LinkCodes.ServerShutdown }));
        await Check("server reports every client disconnected on shutdown", () => serverRecorder.Disconnected == 5);

        await client.DisposeAsync();

        Console.WriteLine(_failures == 0 ? "SELF-TEST PASSED" : $"SELF-TEST FAILED ({_failures} checks)");
        return _failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// A client that connects but never reads. The server keeps sending (pausing only while a lot is queued, like a
    /// game that respects <see cref="LinkPeer.IsSendCongested"/> loosely), so a client that does read would never
    /// be cut off; this one must be, without any send blocking on the way.
    /// </summary>
    private static async Task SlowConsumerAsync(LinkServer server, i32 port, Recorder serverRecorder)
    {
        const i64 limit = 8 * 1024 * 1024;
        var limitBefore = LinkConnection.SendBufferLimit;
        LinkConnection.SendBufferLimit = limit;

        await using var slowProvider = ClientServices(new Recorder());
        var slow = slowProvider.GetRequiredService<LinkEndpointFactory>().CreateClient(Address(port));
        var slowDisconnects = new ConcurrentQueue<LinkDisconnectInfo>();
        slow.Disconnected += (_, info) => slowDisconnects.Enqueue(info);
        await slow.ConnectAsync(new Instrumentation("", "")); // never polls: its inbound buffers fill up
        await Check("slow client connected", () => serverRecorder.Connected == 4);
        LinkConnection.SendBufferLimit = limitBefore; // the server's connection already took the limit

        var slowOnServer = server.GetConnections().Single();
        var flood = await PacedFloodAsync(slowOnServer, limit, sequenceBase: 0, maxCalls: i32.MaxValue);
        Console.WriteLine($"      sent {flood.Sent} calls of ~60 KB, longest call {flood.LongestCall.TotalMilliseconds:F2} ms, " +
                          $"cut off: {flood.Error?.GetType().Name ?? "never"}");
        await Check("sends to a client that stops reading never block", () => flood.LongestCall < TimeSpan.FromMilliseconds(250),
            describe: () => $"longest call {flood.LongestCall.TotalMilliseconds:F1} ms");
        await Check("IsSendCongested reports the lagging client", () => flood.SawCongestion);
        await Check("a client that stops reading is cut off (SendBufferFull)",
            () => flood.Error is not null && serverRecorder.Disconnected == 4 &&
                  serverRecorder.ServerSideReasons.Any(r => r.Reason == LinkDisconnectReason.SendBufferFull),
            describe: () => $"send error: {flood.Error?.Message ?? "none"}, server reasons: {string.Join(", ", serverRecorder.ServerSideReasons)}");
        if (_scheme == QuicTransport.SchemeName)
        {
            await Check("the cut-off client sees RemoteClose (SendBufferFull)",
                () => slowDisconnects.Any(d => d is { Reason: LinkDisconnectReason.RemoteClose, ErrorCode: LinkCodes.SendBufferFull }),
                describe: () => string.Join(", ", slowDisconnects));
        }
        else
        {
            // A byte stream can't deliver the Close frame past the data the client isn't reading (see LinkMuxConnection).
            await Check("the cut-off client is disconnected", () => !slowDisconnects.IsEmpty, IdleTimeout * 3);
            Console.WriteLine($"      client saw {string.Join(", ", slowDisconnects)}");
        }
        await slow.DisposeAsync();
    }

    /// <summary>The same paced load against a client that reads: it must get everything and stay connected.</summary>
    private static async Task ReadingConsumerAsync(LinkServer server, LinkClient client, Recorder clientRecorder)
    {
        const i64 limit = 8 * 1024 * 1024;
        const i32 calls = 300; // ~18 MB, more than twice the limit
        const i32 sequenceBase = 1_000_000;
        var limitBefore = LinkConnection.SendBufferLimit;
        LinkConnection.SendBufferLimit = limit;
        await client.ConnectAsync(new Instrumentation("", ""));
        LinkConnection.SendBufferLimit = limitBefore;

        var connection = server.GetConnections().Single();
        var flood = await PacedFloodAsync(connection, limit, sequenceBase, calls);
        await Check("a client that reads keeps up with the same load (8 MB limit, ~18 MB sent)",
            () => flood.Error is null && clientRecorder.Replies.Count(r => r >= sequenceBase) == calls,
            TimeSpan.FromSeconds(20),
            () => $"error: {flood.Error?.Message ?? "none"}, received {clientRecorder.Replies.Count(r => r >= sequenceBase)}/{calls}");
        await Check("send buffer accounting returns to zero once everything is sent", () => connection.SendBufferedBytes == 0,
            describe: () => $"{connection.SendBufferedBytes} B still counted");
    }

    /// <summary>
    /// Which systems a connection gets: what the listener serves, the peer's roles and token grants, and the server's
    /// policy overriding the token. Runs on extra listeners in the same process as the main self-test server, so it
    /// also shows that a system served on one listener isn't offered on another.
    /// </summary>
    private static async Task AccessAsync(ServiceProvider serverProvider, ServiceProvider clientProvider, Recorder serverRecorder)
    {
        var factory = serverProvider.GetRequiredService<LinkEndpointFactory>();
        var issuer = clientProvider.GetRequiredService<ILinkTokenIssuer>();
        var lifetime = TimeSpan.FromMinutes(5);
        var debugSystem = RpcSystemDescriptors.Get<IDebugSystem>().SystemId;
        var calls = serverRecorder.AccessCalls;

        await using var server = factory.CreateServer(new IPEndPoint(IPAddress.Loopback, 0), _scheme)
            .Serve<IEchoSystem>(LinkRole.Public)
            .Serve<IAdminSystem>(LinkRole.Management)
            .ServeGated<IDebugSystem>(LinkRole.Public | LinkRole.Management);
        server.Start(new RecordingListener(new Recorder()));
        await server.WaitForReady();
        var port = server.LocalEndPoint!.Port;

        await using (var anonymous = await ConnectAsync(clientProvider, port, token: null))
        {
            anonymous.GetProxy<IEchoSystem>().Echo(1, "");
            await Check("access: a client without token gets the public systems", () => serverRecorder.EchoCount > 0);
            await CheckThrows<RpcSystemNotAvailableException>("access: a system the process implements but doesn't serve is not offered",
                () => anonymous.GetProxy<IHiddenSystem>().Hidden("anonymous"));
            await CheckThrows<RpcSystemNotAvailableException>("access: a system served by another listener is not offered here",
                () => anonymous.GetProxy<IStatusSystem>().Status("anonymous"));
            await CheckThrows<RpcSystemNotAvailableException>("access: a system for another role is not offered (Public -> Management)",
                () => anonymous.GetProxy<IAdminSystem>().Admin("anonymous"));
            await CheckThrows<RpcSystemNotAvailableException>("access: a gated system is not offered without a token",
                () => anonymous.GetProxy<IDebugSystem>().Debug("anonymous"));
            await CheckThrows<RpcSystemNotAvailableException>(
                "access: a callback the client implements is not mapped when this server doesn't call it",
                () => server.GetConnections().Single().GetProxy<IEchoReplySystem>().Reply(0, "not called here"));
        }

        var managementToken = issuer.Issue(new LinkTokenClaims(LinkRole.Management, []), lifetime);
        await using (var management = await ConnectAsync(clientProvider, port, managementToken))
        {
            management.GetProxy<IAdminSystem>().Admin("management");
            await Check("access: a Management token gets the Management systems", () => calls.Contains("admin:management"));
            await CheckThrows<RpcSystemNotAvailableException>("access: a gated system is not offered to a token without its grant",
                () => management.GetProxy<IDebugSystem>().Debug("management"));
            await Check("access: the server connection reports the peer's roles",
                () => server.GetConnections().Any(c => c.Access.Roles == LinkRole.Management));
        }

        var debugToken = issuer.Issue(new LinkTokenClaims(LinkRole.Public, [debugSystem]), lifetime);
        await using (var debug = await ConnectAsync(clientProvider, port, debugToken))
        {
            debug.GetProxy<IDebugSystem>().Debug("granted");
            await Check("access: a gated system is offered with a token that grants it", () => calls.Contains("debug:granted"));
            await CheckThrows<RpcSystemNotAvailableException>("access: a grant does not add roles",
                () => debug.GetProxy<IAdminSystem>().Admin("granted"));
        }

        await CheckThrowsAsync<LinkAccessDeniedException>("access: a malformed token is rejected in the handshake",
            () => ConnectAsync(clientProvider, port, new LinkAccessToken([0xFF, 0xFF])));
        var foreignToken = LinkTokenSigner.FromSecret(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)))
            .Issue(new LinkTokenClaims(LinkRole.Management, []), lifetime);
        await CheckThrowsAsync<LinkAccessDeniedException>("access: a token signed with another key is rejected",
            () => ConnectAsync(clientProvider, port, foreignToken));

        // Like game server instances: one scope per server, each serving its scope's implementation.
        await using (var scoped = new ServiceCollection()
                         .AddLogging(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning))
                         .AddScoped<Recorder>()
                         .AddScoped<AccessSide>()
                         .AddScoped<IAdminSystem>(sp => sp.GetRequiredService<AccessSide>())
                         .AddLink(link => AddTransports(link).UseTokenKey(TokenKey))
                         .BuildServiceProvider())
        {
            await using var scopeA = scoped.CreateAsyncScope();
            await using var scopeB = scoped.CreateAsyncScope();
            await using var serverA = await StartScopedAsync(scopeA.ServiceProvider);
            await using var serverB = await StartScopedAsync(scopeB.ServiceProvider);
            await using var toA = await ConnectAsync(clientProvider, serverA.LocalEndPoint!.Port, token: null);
            await using var toB = await ConnectAsync(clientProvider, serverB.LocalEndPoint!.Port, token: null);
            toA.GetProxy<IAdminSystem>().Admin("a");
            toB.GetProxy<IAdminSystem>().Admin("b");
            var callsA = scopeA.ServiceProvider.GetRequiredService<Recorder>().AccessCalls;
            var callsB = scopeB.ServiceProvider.GetRequiredService<Recorder>().AccessCalls;
            await Check("a server created from a scope serves that scope's implementation",
                () => callsA.SequenceEqual(["admin:a"]) && callsB.SequenceEqual(["admin:b"]) && !calls.Contains("admin:a"),
                describe: () => $"A: {string.Join(",", callsA)}, B: {string.Join(",", callsB)}");

            async Task<LinkServer> StartScopedAsync(IServiceProvider services)
            {
                var server = services.GetRequiredService<LinkEndpointFactory>()
                    .CreateServer(new IPEndPoint(IPAddress.Loopback, 0), _scheme, services)
                    .Serve<IAdminSystem>(LinkRole.Public);
                server.Start(new RecordingListener(new Recorder()));
                await server.WaitForReady();
                return server;
            }
        }

        // The policy has the final say: loopback peers always get Management and never more than Public + Management.
        var loopbackRule = new LinkNetworkRule(IPNetwork.Parse("127.0.0.0/8"),
            AllowedRoles: LinkRole.Public | LinkRole.Management, AddedRoles: LinkRole.Management);
        await using var policyServer = factory.CreateServer(new IPEndPoint(IPAddress.Loopback, 0), _scheme)
            .Serve<IAdminSystem>(LinkRole.Management)
            .Serve<IHiddenSystem>(LinkRole.Cluster)
            .UseAccessPolicy(new LinkAccessPolicy([loopbackRule]));
        policyServer.Start(new RecordingListener(new Recorder()));
        await policyServer.WaitForReady();
        var policyPort = policyServer.LocalEndPoint!.Port;

        await using (var trusted = await ConnectAsync(clientProvider, policyPort, token: null))
        {
            trusted.GetProxy<IAdminSystem>().Admin("policy");
            await Check("access: the policy adds a role the client has no token for", () => calls.Contains("admin:policy"));
        }

        var clusterToken = issuer.Issue(new LinkTokenClaims(LinkRole.Public | LinkRole.Cluster, []), lifetime);
        await using (var capped = await ConnectAsync(clientProvider, policyPort, clusterToken))
        {
            await CheckThrows<RpcSystemNotAvailableException>("access: the policy removes a role the token claims",
                () => capped.GetProxy<IHiddenSystem>().Hidden("policy"));
        }

        // Like a peer arriving through an outside proxy: capped to Public, nothing added.
        var proxyRule = new LinkNetworkRule(IPNetwork.Parse("127.0.0.0/8"), AllowedRoles: LinkRole.Public);
        await using var proxyServer = factory.CreateServer(new IPEndPoint(IPAddress.Loopback, 0), _scheme)
            .Serve<IEchoSystem>(LinkRole.Public)
            .UseAccessPolicy(new LinkAccessPolicy([proxyRule]));
        proxyServer.Start(new RecordingListener(new Recorder()));
        await proxyServer.WaitForReady();

        var clusterOnly = issuer.Issue(new LinkTokenClaims(LinkRole.Cluster, []), lifetime);
        await CheckThrowsAsync<LinkAccessDeniedException>("access: a peer left with no allowed role is rejected",
            () => ConnectAsync(clientProvider, proxyServer.LocalEndPoint!.Port, clusterOnly));
    }

    /// <summary>A live connection is recorded, then the recording replays into a fresh client process's implementations.</summary>
    private static async Task ReplayAsync(ServiceProvider serverProvider)
    {
        await using var server = serverProvider.GetRequiredService<LinkEndpointFactory>()
            .CreateServer(new IPEndPoint(IPAddress.Loopback, 0), _scheme)
            .Serve<IEchoSystem>(LinkRole.Public)
            .Calls<IEchoReplySystem>(LinkRole.Public);
        server.Start(new RecordingListener(new Recorder()));
        await server.WaitForReady();
        var port = server.LocalEndPoint!.Port;

        var recordingRecorder = new Recorder();
        await using var recordingProcess = ClientServices(recordingRecorder);
        var buffer = new MemoryStream();
        var capture = new LinkRecorder(buffer, ownsOutput: false);

        await using (var client = recordingProcess.GetRequiredService<LinkEndpointFactory>().CreateClient(Address(port)))
        {
            client.Record(capture, "echo");
            client.HandlePacketsAsync();
            await client.ConnectAsync(new Instrumentation("", ""));
            var echo = client.GetProxy<IEchoSystem>();
            for (var i = 1; i <= 3; i++)
                echo.Echo(i, "reply");
            await Check("replay: the recorded client got its replies", () => recordingRecorder.Replies.Count == 3);
            client.Record(null, "echo");
        }

        await capture.DisposeAsync();
        buffer.Position = 0;

        var replayRecorder = new Recorder();
        await using var replayProcess = ClientServices(replayRecorder);
        var replay = replayProcess.GetRequiredService<LinkEndpointFactory>().LoadReplay(buffer);
        await Check("replay: the recording has the calls sent and received",
            () => replay.Recorded.Count(c => !c.Received) == 3 && replay.Recorded.Count(c => c.Received) == 3 &&
                  replay.Connections.Single().Label == "echo",
            describe: () => string.Join(", ", replay.Recorded.Select(c => $"{(c.Received ? "in" : "out")} {c.SystemSignature}")));

        replay.Start(realTime: false);
        replay.Poll();
        await Check("replay: the replies reach the implementations again, in order, without a connection",
            () => replay.Completed && replayRecorder.Replies.SequenceEqual([1, 2, 3]),
            describe: () => string.Join(",", replayRecorder.Replies));
    }

    /// <summary>Systems served with a factory get one object per connection, shared by its systems, disposed with it.</summary>
    private static async Task SessionsAsync(ServiceProvider serverProvider, ServiceProvider clientProvider,
        Recorder clientRecorder)
    {
        var recorder = new Recorder();
        await using var server = serverProvider.GetRequiredService<LinkEndpointFactory>()
            .CreateServer(new IPEndPoint(IPAddress.Loopback, 0), _scheme)
            .Serve<ICounterSystem>(LinkRole.Public, c => c.Session(() => new CounterSession(recorder)))
            .Serve<IStatusSystem>(LinkRole.Public, c => c.Session(() => new CounterSession(recorder)))
            .Calls<IEchoReplySystem>(LinkRole.Public);
        server.Start(new RecordingListener(new Recorder()));
        await server.WaitForReady();
        var port = server.LocalEndPoint!.Port;

        var a = await ConnectAsync(clientProvider, port, token: null);
        var b = await ConnectAsync(clientProvider, port, token: null);
        a.HandlePacketsAsync();
        b.HandlePacketsAsync();
        foreach (var (client, label, first) in new[] { (a, "a", 1000), (b, "b", 2000) })
        {
            var counter = client.GetProxy<ICounterSystem>();
            counter.Add(first);
            counter.Add(first / 1000);
            counter.Report(label);
            client.GetProxy<IStatusSystem>().Status($"{label}-status");
        }

        await Check("sessions: each connection gets its own instance",
            () => clientRecorder.Replies.Contains(1001) && clientRecorder.Replies.Contains(2002) &&
                  !clientRecorder.Replies.Contains(3003));
        await Check("sessions: one object serves both systems of a connection, another one the other connection",
            () => Instance("a") is { } ia && ia == Instance("a-status") &&
                  Instance("b") is { } ib && ib == Instance("b-status") && ia != ib,
            describe: () => string.Join(", ", recorder.Statuses));

        await a.DisposeAsync();
        await b.DisposeAsync();
        await Check("sessions: disposed when their connection goes", () => recorder.SessionsDisposed == 2);

        string? Instance(string label) =>
            recorder.Statuses.FirstOrDefault(s => s.StartsWith(label + ":", StringComparison.Ordinal))?[(label.Length + 1)..];
    }

    private static async Task<LinkClient> ConnectAsync(ServiceProvider clientProvider, i32 port, LinkAccessToken? token)
    {
        var client = clientProvider.GetRequiredService<LinkEndpointFactory>().CreateClient(Address(port));
        client.AccessToken = token;
        try
        {
            await client.ConnectAsync(new Instrumentation("", ""));
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }

        return client;
    }

    private sealed record FloodResult(i32 Sent, TimeSpan LongestCall, bool SawCongestion, Exception? Error);

    /// <summary>Sends ~60 KB calls as fast as possible, pausing only while 3/4 of <paramref name="limit"/> is queued.</summary>
    private static async Task<FloodResult> PacedFloodAsync(LinkServerConnection connection, i64 limit, i32 sequenceBase,
        i32 maxCalls)
    {
        var reply = connection.GetProxy<IEchoReplySystem>();
        var payload = new string('x', 60_000);
        var longestCall = TimeSpan.Zero;
        var sent = 0;
        var sawCongestion = false;
        var sendTime = Stopwatch.StartNew();
        while (sent < maxCalls && sendTime.Elapsed < TimeSpan.FromSeconds(20))
        {
            var callStart = Stopwatch.GetTimestamp();
            try
            {
                reply.Reply(sequenceBase + sent, payload);
            }
            catch (RpcConnectionClosedException e)
            {
                return new FloodResult(sent, longestCall, sawCongestion, e);
            }

            var elapsed = Stopwatch.GetElapsedTime(callStart);
            if (elapsed > longestCall) longestCall = elapsed;
            sawCongestion |= connection.IsSendCongested;
            sent++;

            // Like a game tick: back off briefly when a lot is queued, then keep sending. A reading peer drains
            // far faster than 60 KB per 10 ms; a peer that does not read never drains and must hit the limit.
            if (connection.SendBufferedBytes > limit * 3 / 4)
                await Task.Delay(10);
        }

        return new FloodResult(sent, longestCall, sawCongestion, null);
    }

    public static async Task<i32> RunChildAsync(i32 port, string scheme)
    {
        _scheme = scheme;
        LinkConnection.IdleTimeout = IdleTimeout;
        await using var provider = ClientServices(new Recorder());
        var client = provider.GetRequiredService<LinkEndpointFactory>().CreateClient(Address(port));
        await client.ConnectAsync(new Instrumentation("", ""));
        client.HandlePacketsAsync();
        await Task.Delay(Timeout.Infinite); // killed by the parent
        return 0;
    }

    private static Uri Address(i32 port) => LinkAddress.From(_scheme, new IPEndPoint(IPAddress.Loopback, port));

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

    private static async Task CheckThrowsAsync<TException>(string name, Func<Task> action) where TException : Exception
    {
        try
        {
            await action();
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
            Console.WriteLine($"FAIL  {name} ({e})");
        }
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
            Console.WriteLine($"FAIL  {name} ({e})");
        }

        return Task.CompletedTask;
    }
}
