using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Net;
using System.Numerics;
using Engine.Common.Core;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Networking.Transport.Quic;
using Engine.Common.Core.Networking.Transport.Tcp;
using Engine.Common.Core.Rpc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tools.TestRpc;

[RpcSystem("bench.server", 1)]
public interface IBenchServer : IRpcSystem
{
    void Ping(i64 id, i64 sentTicks);
    void Request(i32 id, i64 sentTicks, Vector3 position, Quaternion rotation, string name, i32[] values);
}

[RpcSystem("bench.client", 1)]
public interface IBenchClient : IRpcSystem
{
    void Pong(i64 id, i64 sentTicks);
    void Response(i32 id, i64 sentTicks, Vector3 position, Quaternion rotation, string name, i32[] values);
}

public sealed class BenchState
{
    public volatile bool Reply;
    public i64 Received;
    public i64 Target;
    public TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Reset(i64 target, bool reply)
    {
        Interlocked.Exchange(ref Received, 0);
        Target = target;
        Reply = reply;
        Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Hit()
    {
        if (Interlocked.Increment(ref Received) == Target) Done.TrySetResult();
    }
}

public sealed class BenchServer(BenchState state) : IBenchServer
{
    public void Ping(i64 id, i64 sentTicks)
    {
        state.Hit();
        if (state.Reply) this.GetProxy<IBenchClient>().Pong(id, sentTicks);
    }

    public void Request(i32 id, i64 sentTicks, Vector3 position, Quaternion rotation, string name, i32[] values)
    {
        state.Hit();
        if (state.Reply) this.GetProxy<IBenchClient>().Response(id, sentTicks, position, rotation, name, values);
    }
}

/// <summary>Client side of the ping-pong chains: every reply triggers the next request.</summary>
public sealed class BenchClient(BenchState state) : IBenchClient
{
    public i64 Remaining;

    public void Pong(i64 id, i64 sentTicks)
    {
        state.Hit();
        if (Interlocked.Decrement(ref Remaining) >= 0) this.GetProxy<IBenchServer>().Ping(id + 1, sentTicks);
    }

    public void Response(i32 id, i64 sentTicks, Vector3 position, Quaternion rotation, string name, i32[] values)
    {
        state.Hit();
        if (Interlocked.Decrement(ref Remaining) >= 0)
            this.GetProxy<IBenchServer>().Request(id + 1, sentTicks, position, rotation, name, values);
    }
}

/// <summary>Samples GCAllocationTick events (one per ~100 KB allocated) to attribute allocations to types.</summary>
internal sealed class AllocationSampler : EventListener
{
    public readonly ConcurrentDictionary<string, i64> BytesByType = new();
    public volatile bool Recording;

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1 /* GC */);
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (!Recording || e.EventName is null || !e.EventName.StartsWith("GCAllocationTick", StringComparison.Ordinal))
            return;
        var type = e.Payload?[e.PayloadNames!.IndexOf("TypeName")] as string ?? "?";
        var amountIndex = e.PayloadNames!.IndexOf("AllocationAmount64");
        var amount = amountIndex >= 0 ? Convert.ToInt64(e.Payload![amountIndex]) : 100_000;
        BytesByType.AddOrUpdate(type, amount, (_, v) => v + amount);
    }
}

public static class AllocBench
{
    private const i32 DefaultIterations = 200_000;
    private static i32 Warmup = 20_000;
    private static i32 Iterations = DefaultIterations;

    /// <summary>Scales the iteration count down for big payloads so a run stays around <paramref name="byteBudget"/> of traffic.</summary>
    private static void SetCounts(i32 payloadBytes, i64 byteBudget)
    {
        Iterations = (i32)Math.Clamp(byteBudget / Math.Max(1, payloadBytes), 2_000, DefaultIterations);
        Warmup = Math.Max(500, Iterations / 10);
    }

    private static void ResetCounts()
    {
        Iterations = DefaultIterations;
        Warmup = 20_000;
    }

    /// <param name="richBytes">Approximate size of the rich call's int[] payload.</param>
    /// <param name="scheme">The transport to measure: <c>quic</c>, <c>tcp</c> or <c>tcp+tls</c>.</param>
    public static async Task<i32> RunAsync(i32 richBytes, string scheme)
    {
        var serverState = new BenchState();
        var clientState = new BenchState();
        var benchClient = new BenchClient(clientState);

        await using var serverProvider = new ServiceCollection()
            .AddLogging(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning))
            .AddSingleton(serverState)
            .AddAsRpcSystem<IBenchServer, BenchServer>()
            .AddBenchClientProxy()
            .AddSingleton<RpcSystemRegistry>().AddLink(link => link.AddQuic().AddTcp(TcpSecurity.Plain).AddTcp(TcpSecurity.Tls))
            .BuildServiceProvider();
        await using var clientProvider = new ServiceCollection()
            .AddLogging(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning))
            .AddSingleton(clientState)
            .AddSingleton(benchClient)
            .AddAsRpcSystem<IBenchClient, BenchClient>()
            .AddBenchServerProxy()
            .AddSingleton<RpcSystemRegistry>().AddLink(link => link.AddQuic().AddTcp(TcpSecurity.Plain).AddTcp(TcpSecurity.Tls))
            .BuildServiceProvider();

        var server = serverProvider.GetRequiredService<LinkEndpointFactory>().CreateServer(new IPEndPoint(IPAddress.Loopback, 0), scheme)
            .Serve<IBenchServer>(LinkRole.Public)
            .Calls<IBenchClient>(LinkRole.Public);
        server.Start(new SilentListener());
        await server.WaitForReady();
        var client = clientProvider.GetRequiredService<LinkEndpointFactory>()
            .CreateClient(LinkAddress.From(scheme, new IPEndPoint(IPAddress.Loopback, server.LocalEndPoint!.Port)));
        await client.ConnectAsync(new Instrumentation("", ""));
        client.HandlePacketsAsync();
        var proxy = client.GetProxy<IBenchServer>();

        var name = "player-0042";
        var values = Enumerable.Range(0, Math.Max(1, richBytes / 4)).ToArray();
        var position = new Vector3(1, 2, 3);
        var rotation = Quaternion.Identity;

        Console.WriteLine($"Runtime {Environment.Version}, {(Debugger.IsAttached ? "debugger" : "no debugger")}, " +
                          $"{(IsDebugBuild() ? "DEBUG build" : "Release build")}, server GC: {System.Runtime.GCSettings.IsServerGC}, transport: {scheme}");
        Console.WriteLine($"Rich call payload: Vector3 + Quaternion + \"{name}\" + int[{values.Length}] (+ id, ticks), ~{values.Length * 4 + 60} B");
        Console.WriteLine();

        await OneWay("one-way Ping(long,long)", serverState, () => proxy.Ping(1, 2));
        SetCounts(richBytes, 2_000_000_000);
        await OneWay("one-way Request(rich)", serverState,
            () => proxy.Request(1, 2, position, rotation, name, values));
        ResetCounts();

        using var sampler = new AllocationSampler();
        await RoundTrip("round trip Ping/Pong", serverState, clientState, benchClient, null,
            () => proxy.Ping(0, Stopwatch.GetTimestamp()));
        SetCounts(richBytes, 400_000_000);
        await RoundTrip("round trip Request/Response (rich)", serverState, clientState, benchClient, sampler,
            () => proxy.Request(0, Stopwatch.GetTimestamp(), position, rotation, name, values));

        Console.WriteLine();
        Console.WriteLine($"Sampled allocation sources during the rich round trips (~100 KB per sample, {Iterations:N0} round trips):");
        var samples = sampler.BytesByType.ToArray();
        var total = samples.Sum(kv => kv.Value);
        foreach (var (type, bytes) in samples.OrderByDescending(kv => kv.Value).Take(15))
            Console.WriteLine($"  {bytes * 100.0 / total,5:F1}%  ~{bytes / (f64)Iterations,6:F1} B/rt  {type}");

        await client.DisposeAsync();
        await server.DisposeAsync();
        return 0;
    }

    private static async Task OneWay(string label, BenchState serverState, Action send)
    {
        serverState.Reset(Warmup, reply: false);
        for (var i = 0; i < Warmup; i++) send();
        await serverState.Done.Task;

        Settle();
        serverState.Reset(Iterations, reply: false);
        var gc0 = GC.CollectionCount(0);
        var gc1 = GC.CollectionCount(1);
        var gc2 = GC.CollectionCount(2);
        var processBefore = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();

        // Send from one dedicated thread so its counter isolates the proxy + framing + pipe write path.
        var callerBytes = await Task.Factory.StartNew(() =>
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < Iterations; i++) send();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }, TaskCreationOptions.LongRunning);
        await serverState.Done.Task;

        sw.Stop();
        var processBytes = GC.GetTotalAllocatedBytes(precise: true) - processBefore;
        Console.WriteLine($"{label,-36} caller {callerBytes / (f64)Iterations,7:F1} B/call | whole process {processBytes / (f64)Iterations,7:F1} B/call | " +
                          $"{Iterations / sw.Elapsed.TotalSeconds,9:N0} calls/s | GCs gen0/1/2: {GC.CollectionCount(0) - gc0}/{GC.CollectionCount(1) - gc1}/{GC.CollectionCount(2) - gc2} | n={Iterations:N0}");
    }

    private static async Task RoundTrip(string label, BenchState serverState, BenchState clientState,
        BenchClient benchClient, AllocationSampler? sampler, Action start)
    {
        async Task Chain(i64 count)
        {
            serverState.Reset(count, reply: true);
            clientState.Reset(count, reply: false);
            Interlocked.Exchange(ref benchClient.Remaining, count - 1);
            start();
            await clientState.Done.Task;
        }

        await Chain(Warmup);
        Settle();
        var gc0 = GC.CollectionCount(0);
        var gc1 = GC.CollectionCount(1);
        var gc2 = GC.CollectionCount(2);
        var before = GC.GetTotalAllocatedBytes(precise: true);
        if (sampler is not null) sampler.Recording = true;
        var sw = Stopwatch.StartNew();
        await Chain(Iterations);
        sw.Stop();
        if (sampler is not null) sampler.Recording = false;
        var bytes = GC.GetTotalAllocatedBytes(precise: true) - before;
        Console.WriteLine($"{label,-36} whole process {bytes / (f64)Iterations,7:F1} B/round trip | " +
                          $"{Iterations / sw.Elapsed.TotalSeconds,9:N0} rt/s ({sw.Elapsed.TotalMicroseconds / Iterations:F1} µs) | " +
                          $"GCs gen0/1/2: {GC.CollectionCount(0) - gc0}/{GC.CollectionCount(1) - gc1}/{GC.CollectionCount(2) - gc2} | n={Iterations:N0}");
    }

    private static void Settle()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static bool IsDebugBuild()
    {
#if DEBUG
        return true;
#else
        return false;
#endif
    }

    private sealed class SilentListener : QServerEventListener
    {
        public void OnClientConnected(LinkServer server, LinkServerConnection connection) { }
        public void OnClientDisconnected(LinkServerConnection connection) { }
        public void OnConnectionFailed(LinkServer server, IPEndPoint? connection, Exception exception) { }
    }
}
