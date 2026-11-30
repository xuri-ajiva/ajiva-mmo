using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Numerics;
using System.Runtime.CompilerServices;
using Common;
using Common.Ecs;
using Common.Helpers;
using Common.Networking;
using Common.Networking.Link;
using Common.Networking.Link.Auth;
using Common.Networking.Rpc;
using Common.Networking.Transport.Quic;
using Common.Networking.Transport.Tcp;
using Common.Rpc;
using Common.SpacialPartitioning;
using MemoryPack;
using MemoryPack.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace TestRpc;

[RpcSystem("chat.client", 1)]
public partial interface IChatClientSystem : IRpcSystem
{
    void ReceiveMessage(i64 timestampSend, string from, string text, bool silent);
}

[RpcSystem("chat.server", 1)]
public partial interface IChatServerSystem : IRpcSystem
{
    void SendMessage(i64 timestamp, string from, string text, bool silent);
}

[RpcSystem("ping.pong", 1)]
public partial interface IPingPongSystem : IRpcSystem
{
    void Ping(i64 startTime, i64 total, i64 count);
    void BigData(i64 sendTime, u8[] data);

    void Test(string data, String a, int x, long y, float f, double d, bool b, decimal dec, List<int> list,
        Dictionary<string, int> dict, HashSet<string> set,
        Span<byte> span, ReadOnlySpan<byte> readOnlySpan,
        Memory<EntityId> memory, ReadOnlyMemory<Vector3?> readOnlyMemory,
        ActivityTraceFlags traceFlags,
        Guid guid,
        Packets.ServerType type,
        NetEntId EntityId,
        Vector3? Position,
        Quaternion? Rotation,
        Vector3? Velocity,
        PositionChunkData chunkData,
        string[] IpEndpoints
    );
}

[MemoryPackable]
public partial record struct TestData(
    string data,
    String a,
    int x,
    long y,
    float f,
    double d,
    bool b,
    decimal dec,
    List<int> list,
    Dictionary<string, int> dict,
    HashSet<string> set,
    ActivityTraceFlags traceFlags,
    Guid guid,
    Packets.ServerType type,
    NetEntId EntityId,
    Vector3? Position,
    Quaternion? Rotation,
    Vector3? Velocity,
    PositionChunkData chunkData,
    string[] IpEndpoints);

public class PingPongImple(ILogger<PingPongImple> logger) : IPingPongSystem
{
    public void Ping(i64 startTime, i64 total, i64 count)
    {
        if (count >= total)
        {
            var totalTime = Stopwatch.GetElapsedTime(startTime).TotalMilliseconds;
            logger.LogInformation(
                "Pong received, test complete! Took: {Latency:F2}ms, Messages: {Total}, RPS: {RPS:F2}", totalTime,
                total, total / (totalTime / 1000.0));
            return;
        }

        if (count % 10000 == 0)
            logger.LogInformation("Pong received, remaining: {Remaining}", total - count);

        this.GetProxy<IPingPongSystem>().Ping(startTime, total, count + 1);
    }

    public void BigData(i64 sendTime, u8[] data)
    {
        var latencyMS = Stopwatch.GetElapsedTime(sendTime).TotalMilliseconds;
        logger.LogInformation(
            "BigData received, size: {Size} bytes, latency: {Latency:F2}ms, throughput: {Throughput:F2} MB/s",
            data.Length, latencyMS, data.Length / (1024.0 * 1024.0) / (latencyMS / 1000.0));
    }

    public void Test(string data, string a, int x, long y, float f, double d, bool b, decimal dec, List<int> list,
        Dictionary<string, int> dict,
        HashSet<string> set, Span<byte> span, ReadOnlySpan<byte> readOnlySpan, Memory<EntityId> memory,
        ReadOnlyMemory<Vector3?> readOnlyMemory,
        ActivityTraceFlags traceFlags, Guid guid, Packets.ServerType type, NetEntId EntityId, Vector3? Position,
        Quaternion? Rotation, Vector3? Velocity, PositionChunkData chunkData, string[] IpEndpoints)
    {
        /*
                     pingPong.Test(
                "TestData",
                "String value",
                42,
                1234567890123456789,
                3.14f,
                2.71828,
                true,
                12345.6789m,
                [1, 2, 3, 4, 5],
                new Dictionary<string, int> { { "one", 1 }, { "two", 2 } },
                ["apple", "banana", "cherry"],
                [1, 2, 3, 4, 5],
                [5, 4, 3, 2, 1],
                new Memory<EntityId>([new EntityId(1), new EntityId(2)]),
                new ReadOnlyMemory<Vector3?>([new Vector3(1, 2, 3), null]),
                ActivityTraceFlags.Recorded,
                Guid.NewGuid(),
                Packets.ServerType.EntryPoint,
                new NetEntId(123, new EntityId(23)),
                new Vector3(10, 20, 30),
                Quaternion.Identity,
                new Vector3(0.1f, 0.2f, 0.3f),
                PositionChunkData.QuantizeFor(new ChunkCoord(0, 0, 0, 0),
                    new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1)), new Vector3(5, 10, 15)),
                ["asd"]);
         */

        Expect(data == "TestData");
        Expect(a == "String value");
        Expect(x == 42);
        Expect(y == 1234567890123456789);
        Expect(Math.Abs(f - 3.14f) < 0.001);
        Expect(Math.Abs(d - 2.71828) < 0.00001);
        Expect(b);
        Expect(dec == 12345.6789m);
        Expect(list.SequenceEqual([1, 2, 3, 4, 5]));
        Expect(dict.Count == 2 && dict["one"] == 1 && dict["two"] == 2);
        Expect(set.SetEquals(["apple", "banana", "cherry"]));
        Expect(span.SequenceEqual(new u8[] { 1, 2, 3, 4, 5 }));
        Expect(readOnlySpan.SequenceEqual(new u8[] { 5, 4, 3, 2, 1 }));
        Expect(memory.Span.SequenceEqual(new[] { new EntityId(1), new EntityId(2) }));
        Expect(readOnlyMemory.Length == 2);
        Expect(readOnlyMemory.Span[0] == new Vector3(1, 2, 3));
        Expect(readOnlyMemory.Span[1] == null);
        Expect(traceFlags == ActivityTraceFlags.Recorded);
        Expect(guid != Guid.Empty);
        Expect(type == Packets.ServerType.EntryPoint);
        Expect(EntityId.Server == 123 && EntityId.Entity == new EntityId(23));
        Expect(Position == new Vector3(10, 20, 30));
        Expect(Rotation == Quaternion.Identity);
        Expect(Velocity == new Vector3(0.1f, 0.2f, 0.3f));
        Expect(chunkData == PositionChunkData.QuantizeFor(new ChunkCoord(0, 0, 0, 0),
            new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1)), new Vector3(5, 10, 15)));
        Expect(IpEndpoints.SequenceEqual(new[] { "asd" }));
        Interlocked.Increment(ref TestCallsPassed);
    }

    public static i32 TestCallsPassed;

    private static void Expect(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition)
            throw new InvalidOperationException($"Unexpected RPC payload. Expected {expression}.");
    }
}

// Chat Server Implementation
public class ChatServer : IChatServerSystem
{
    private readonly List<(string from, i64 timestamp, string text)> _messages = new();
    private readonly ILogger _logger;
    private LinkServer? _server;
    public ChatServer(ILogger<ChatServer> logger) => _logger = logger;

    public void SendMessage(i64 timestamp, string from, string text, bool silent)
    {
        _messages.Add((from, timestamp, text));
        var now = Stopwatch.GetTimestamp();
        var latencyMs = (now - timestamp) / (double)Stopwatch.Frequency * 1000;
        if (!silent)
            _logger.LogInformation("[SERVER] {From}: {Text} (latency: {Latency:F2}ms)", from, text, latencyMs);

        if (_server is { } server)
        {
            foreach (var connection in server.GetConnections())
            {
                try
                {
                    connection.GetProxy<IChatClientSystem>()
                        .ReceiveMessage(timestamp, from, text, silent);
                }
                catch (RpcConnectionClosedException)
                {
                    // Client left while we were broadcasting.
                }
            }
        }
    }

    public void SetServer(LinkServer server)
    {
        _server = server;
    }
}

// Chat Client Implementation
public class ChatClient : IChatClientSystem
{
    private readonly ILogger _logger;

    public ChatClient(ILogger<ChatClient> logger) => _logger = logger;

    public void ReceiveMessage(i64 timestampSend, string from, string text, bool silent)
    {
        var now = Stopwatch.GetTimestamp();
        var latencyMs = (now - timestampSend) / (double)Stopwatch.Frequency * 1000;
        if (!silent) _logger.LogInformation("[CLIENT] {From}: {Text} (latency: {Latency:F2}ms)", from, text, latencyMs);
    }
}

class Program
{
    static async Task<i32> Main(string[] args)
    {
        var scheme = QuicTransport.SchemeName;
        if (args.Length > 0 && args[0] == "--selftest")
            return await SelfTest.RunAsync(args.Length > 1 ? args[1] : scheme);
        if (args.Length > 0 && args[0] == "--allocbench")
            return await AllocBench.RunAsync(args.Length > 1 ? i32.Parse(args[1]) : 64, args.Length > 2 ? args[2] : scheme);
        if (args.Length > 2 && args[0] == "--selftest-child")
            return await SelfTest.RunChildAsync(i32.Parse(args[1]), args[2]);

        await RunInteractiveAsync();
        return 0;
    }

    static async Task RunInteractiveAsync()
    {
        if (!Console.IsOutputRedirected) Console.Clear();
        Console.WriteLine("╔════════════════════════════════════════════════╗");
        Console.WriteLine("║    RPC Chat using LinkEndpointFactory Infrastructure      ║");
        Console.WriteLine("╚════════════════════════════════════════════════╝\n");

        Console.Write("Are you running as [S]erver or [C]lient or [M]any Clients? ");
        var mode = Console.ReadLine()?.ToUpper();

        if (mode == "S")
            await RunServerAsync();
        else if (mode == "C")
            await RunClientAsync();
        else if (mode == "M")
        {
            Console.Write("How many clients to run? ");
            var countStr = Console.ReadLine();
            var count = int.TryParse(countStr, out var c) ? c : 10;
            await RunAutoClientAsync(count);
        }
        else
            Console.WriteLine("Invalid choice");
    }

    static async Task RunServerAsync()
    {
        Console.Write("Enter port to listen on (default 5000): ");
        var portStr = Console.ReadLine();
        var port = int.TryParse(portStr, out var p) ? p : 5000;

        // Build services with RPC infrastructure
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Information));

        // Register RPC systems
        services.AddAsRpcSystem<IChatServerSystem, ChatServer>();
        services.AddAsRpcSystem<IPingPongSystem, PingPongImple>();
        services.AddPingPongSystemProxy();
        services.AddChatClientSystemProxy();
        services.AddSingleton<RpcSystemRegistry>();

        // Add LinkEndpointFactory
        services.AddLink(link => link.AddQuic().AddTcp(TcpSecurity.Plain).AddTcp(TcpSecurity.Tls));

        var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger<Program>>();
        var factory = provider.GetRequiredService<LinkEndpointFactory>();
        var server = factory.CreateServer(port)
            .Serve<IChatServerSystem>(LinkRole.Public)
            .Serve<IPingPongSystem>(LinkRole.Public)
            .Calls<IChatClientSystem>(LinkRole.Public)
            .Calls<IPingPongSystem>(LinkRole.Public);
        var chatServer = provider.GetRequiredService<IChatServerSystem>() as ChatServer;
        chatServer.SetServer(server);

        server.Start(new SevlListener());
        logger.LogInformation("Server created, listening on port {Port}", port);
        logger.LogInformation("Type messages to broadcast (type 'quit' to exit):\n");

        server.HandlePacketsAsync();

        /*_ = AsyncHelper.Run(async () =>
        {
            while (true)
            {
                var connections = server.GetConnections().ToArray();
                logger.LogInformation("Connected clients: {Count}, State: {Status}", connections.Count(),
                    string.Join(',', connections.Select(x => x.State)));
                await Task.Delay(1000);
            }
        }, logger);*/

        var serverImpl = provider.GetRequiredService<IChatServerSystem>();

        try
        {
            while (true)
            {
                var input = Console.ReadLine();
                if (input?.ToLower() == "quit")
                    break;
                if (input?.ToLower() == "clients")
                {
                    var connections = server.GetConnections();
                    logger.LogInformation("Connected clients: {Count}", connections.Count());
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(input))
                {
                    var timestamp = Stopwatch.GetTimestamp();
                    serverImpl.SendMessage(timestamp, "SERVER", input, false);
                }
            }
        }
        finally
        {
            await server.DisposeAsync();
            await provider.DisposeAsync();
        }
    }

    static async Task RunClientAsync()
    {
        Console.Write("Enter your name: ");
        var clientName = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(clientName))
            clientName = "Client";
        Console.Write("Enter server host (default localhost): ");
        var host = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(host))
            host = "127.0.0.1";

        Console.Write("Enter server port (default 5000): ");
        var portStr = Console.ReadLine();
        var port = int.TryParse(portStr, out var p) ? p : 5000;

        // Build services with RPC infrastructure
        var services = new ServiceCollection();
        services.AddChatServerSystemProxy();
        services.AddPingPongSystemProxy();
        services.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Information));

        // Register RPC systems and proxies
        services.AddAsRpcSystem<IPingPongSystem, PingPongImple>();
        services.AddAsRpcSystem<IChatClientSystem, ChatClient>();
        services.AddSingleton<RpcSystemRegistry>();

        // Add LinkEndpointFactory
        services.AddLink(link => link.AddQuic().AddTcp(TcpSecurity.Plain).AddTcp(TcpSecurity.Tls));

        var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger<Program>>();
        var factory = provider.GetRequiredService<LinkEndpointFactory>();

        logger.LogInformation("Connecting to {Host}:{Port} as '{ClientName}'...\n", host, port, clientName);

        try
        {
            var endpoint = new IPEndPoint(IPAddress.Parse(host), port);
            var client = factory.CreateClient(endpoint);
            await client.ConnectAsync(new Instrumentation("", ""));

            logger.LogInformation("Connected! Type messages (type 'quit' to exit):\n");

            var clientImpl = client.GetProxy<IChatServerSystem>();
            var pingPong = client.GetProxy<IPingPongSystem>();

            pingPong.Test(
                "TestData",
                "String value",
                42,
                1234567890123456789,
                3.14f,
                2.71828,
                true,
                12345.6789m,
                [1, 2, 3, 4, 5],
                new Dictionary<string, int> { { "one", 1 }, { "two", 2 } },
                ["apple", "banana", "cherry"],
                [1, 2, 3, 4, 5],
                [5, 4, 3, 2, 1],
                new Memory<EntityId>([new EntityId(1), new EntityId(2)]),
                new ReadOnlyMemory<Vector3?>([new Vector3(1, 2, 3), null]),
                ActivityTraceFlags.Recorded,
                Guid.NewGuid(),
                Packets.ServerType.EntryPoint,
                new NetEntId(123, new EntityId(23)),
                new Vector3(10, 20, 30),
                Quaternion.Identity,
                new Vector3(0.1f, 0.2f, 0.3f),
                PositionChunkData.QuantizeFor(new ChunkCoord(0, 0, 0, 0),
                    new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1)), new Vector3(5, 10, 15)),
                ["asd"]);

            client.HandlePacketsAsync();

            while (true)
            {
                var input = Console.ReadLine();
                if (input?.ToLower() == "quit")
                    break;

                if (input?.ToLower() == "ping")
                {
                    logger.LogInformation("Ping Pong RPS Test");
                    pingPong.Ping(Stopwatch.GetTimestamp(), 1000000, 0);
                    continue;
                }

                if (input?.ToLower().StartsWith("big") ?? false)
                {
                    logger.LogInformation("Sending big data...");
                    var amount = input[3..];
                    var data = new u8[(i32.TryParse(amount, out var mb) ? mb : 10) * 1024 * 1024];
                    new Random().NextBytes(data);
                    pingPong.BigData(Stopwatch.GetTimestamp(), data);
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(input))
                {
                    var timestamp = Stopwatch.GetTimestamp();
                    clientImpl.SendMessage(timestamp, clientName, input, false);
                }
            }

            await client.DisconnectAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Connection error");
        }
        finally
        {
            provider.Dispose();
        }
    }

    static async Task RunAutoClientAsync(i32 clients)
    {
        Console.Write("Enter your name: ");
        var clientName = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(clientName))
            clientName = "Client";
        Console.Write("Enter server host (default localhost): ");
        var host = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(host))
            host = "127.0.0.1";

        Console.Write("Enter server port (default 5000): ");
        var portStr = Console.ReadLine();
        var port = int.TryParse(portStr, out var p) ? p : 5000;

        // Build services with RPC infrastructure
        var services = new ServiceCollection();
        services.AddChatServerSystemProxy();
        services.AddPingPongSystemProxy();
        services.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Information));

        // Register RPC systems and proxies
        services.AddAsRpcSystem<IPingPongSystem, PingPongImple>();
        services.AddAsRpcSystem<IChatClientSystem, ChatClient>();
        services.AddSingleton<RpcSystemRegistry>();

        // Add LinkEndpointFactory
        services.AddLink(link => link.AddQuic().AddTcp(TcpSecurity.Plain).AddTcp(TcpSecurity.Tls));

        var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger<Program>>();
        var factory = provider.GetRequiredService<LinkEndpointFactory>();

        logger.LogInformation("Spawning {Count} clients", clients);

        try
        {
            var endpoint = new IPEndPoint(IPAddress.Parse(host), port);
            List<Task> clientTasks = new(clients);
            for (int i = 0; i < clients; i++)
            {
                var client = factory.CreateClient(endpoint);
                await client.ConnectAsync(new Instrumentation("", ""));

                var clientImpl = client.GetProxy<IChatServerSystem>();

                client.HandlePacketsAsync();
                var i1 = i;
                clientTasks.Add(AsyncHelper.Run(async () =>
                {
                    var name = $"{clientName}_{i1 + 1}";
                    var count = 0;
                    while (true)
                    {
                        var message = $"Hello from {name} - {++count}";
                        var timestamp = Stopwatch.GetTimestamp();
                        clientImpl.SendMessage(timestamp, name, message, true);
                        await Task.Delay(1000);
                    }
                }, logger));

                await Task.Delay(100);
            }

            await Task.WhenAll(clientTasks);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Connection error");
        }
        finally
        {
            provider.Dispose();
        }
    }
}

internal class SevlListener : QServerEventListener
{
    public void OnClientConnected(LinkServer server, LinkServerConnection connection)
    {
        Console.WriteLine("Client connected: {0}", connection);
    }

    public void OnClientDisconnected(LinkServerConnection connection)
    {
        Console.WriteLine("Client disconnected: {0}", connection);
    }

    public void OnConnectionFailed(LinkServer server, IPEndPoint? connection, Exception exception)
    {
        Console.WriteLine("Connection failed: {0}, Exception: {1}", connection, exception);
    }
}
