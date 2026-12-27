using System.Diagnostics;
using System.Numerics;
using Engine.Common.Core;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tidepool;
using Tidepool.Bots;

// Players without a screen, over real connections. They play, measure how long the server takes to answer and check what it
// sends. One process can't take more than some 250 busy QUIC connections, so start several, each with its own seed.
// usage: Tidepool.Bots --gateway quic://localhost:7797 --bots 100 [--seconds 60] [--anglers 0.05] [--observers 2] [--seed 1] [--rate 50]
var builder = Host.CreateApplicationBuilder(args);
builder.AddServiceDefaults();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddSingleton<BotInbox>();
builder.Services.AddAsRpcSystem<ITideClient, BotInbox>();
builder.Services.AddAsRpcSystem<IWorldStream, BotInbox>();
builder.Services.AddAsRpcSystem<IGatewayClient, BotInbox>();
builder.Services.AddAsRpcSystem<IGatewayClockClient, BotInbox>();
builder.Services.AddGatewayProxy().AddGatewayClockProxy().AddTidePlayerProxy();
using var host = builder.Build();

T Option<T>(string name, T otherwise) => builder.Configuration.GetValue(name, otherwise)!;
var (gatewayAddress, count, seconds) = (Option("gateway", "quic://localhost:7797"), Option("bots", 100), Option("seconds", 60));
var (anglers, observers, seed, rate) = (Option("anglers", 0.05), Option("observers", 2), Option("seed", 1), Option("rate", 50));

var inbox = host.Services.GetRequiredService<BotInbox>();
var factory = host.Services.GetRequiredService<LinkEndpointFactory>();
var instrumentation = host.Services.GetRequiredService<Instrumentation>();

await using var gateway = factory.CreateClient();
await gateway.ConnectAsync(instrumentation, gatewayAddress);
gateway.GetProxy<IGateway>().Join(Guid.NewGuid());
for (var waited = Stopwatch.StartNew(); inbox.Servers.Length == 0 || inbox.Grid is null; await Task.Delay(5))
{
    if (waited.Elapsed.TotalSeconds > 60) throw new TimeoutException("The gateway names no game server.");
    gateway.HandlePackets();
}

var ticks = (await inbox.Clock.SyncAsync(gateway.GetProxy<IGatewayClock>().RequestSample, CancellationToken.None)).Schedule;
var random = new Random(seed);
var grid = inbox.Grid!.Value;
Console.WriteLine($"{inbox.Servers.Length} servers, {1 / ticks.Interval.TotalSeconds:0} ticks/s, chunks of {grid.ChunkSize.X}");

// Shore water and beach are what everyone can reach.
var waypoints = ParallelEnumerable.Range(0, 16).Select(_ =>
{
    lock (random)
    {
        var y = random.NextDouble() * TideWorld.Size;
        return new Vector2((f32)(Coast.XAt(y) + random.NextDouble() * 1200 - 750), (f32)y);
    }
}).Select(at => Route.To(at, 60)).ToArray();
var world = new BotWorld(inbox.Tally, ticks, waypoints);

var bots = new Bot?[count];
var joined = 0;
var ending = new CancellationTokenSource();
var threadCount = Option("threads", 2);
var threads = Enumerable.Range(0, threadCount).Select(index => new Thread(() => Run(index))).ToArray();
foreach (var thread in threads) thread.Start();

var retries = 0;
var connecting = Stopwatch.StartNew();
var nextStart = 0;
await Parallel.ForAsync(0, count, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (index, _) =>
{
    // Players come one after the other, not all at once.
    var due = TimeSpan.FromSeconds(Interlocked.Increment(ref nextStart) / (f64)rate) - connecting.Elapsed;
    if (due > TimeSpan.Zero) await Task.Delay(due);
    while (connecting.Elapsed.TotalSeconds < count / (f64)rate + 30)
    {
        var client = factory.CreateClient();
        var part = (index + 0.5) / count;
        var role = part < anglers ? Role.Angler : ((part - anglers) / (1 - anglers)) switch { < 0.4 => Role.Wanderer, < 0.8 => Role.Chaser, _ => Role.Stander };
        // Every so many, so that they have different roles.
        var isObserver = observers > 0 && index % Math.Max(count / observers, 1) == count / observers / 2;
        var bot = new Bot(world, client, role, seed * 100_003 + index, isObserver ? new Observer(grid) : null);
        inbox.Add(bot);
        try
        {
            await client.ConnectAsync(instrumentation, inbox.Servers[0]);
            client.GetProxy<ITidePlayer>().Enter($"bot{seed}-{index}");
            Volatile.Write(ref bots[index], bot);
            Interlocked.Increment(ref joined);
            return;
        }
        catch (Exception exception)
        {
            if (Interlocked.Increment(ref retries) == 1) Console.WriteLine($"First failed connection: {exception}");
            inbox.Remove(bot);
            await client.DisposeAsync();
        }
    }
});
Console.WriteLine($"{joined} of {count} connected in {connecting.Elapsed.TotalSeconds:0.0} s with {retries} retries");

inbox.Tally.Take(TimeSpan.FromSeconds(1), 1);
var measured = Stopwatch.StartNew();
for (var end = seconds; end > 0; end -= 10)
{
    await Task.Delay(TimeSpan.FromSeconds(Math.Min(end, 10)));
    var playing = bots.Count(bot => bot is { IsPlaying: true });
    Console.WriteLine($"{playing} play | {inbox.Tally.Take(measured.Elapsed, playing)} | CPU {Environment.CpuUsage.TotalTime.TotalSeconds:0} s");
    measured.Restart();
}

ending.Cancel();
foreach (var thread in threads) thread.Join();
await Task.WhenAll(bots.Where(bot => bot is not null).Select(bot => bot!.Client.DisposeAsync().AsTask()));

void Run(i32 thread)
{
    var routed = Vector2.Zero;
    while (!ending.IsCancellationRequested)
    {
        var started = Stopwatch.GetTimestamp();
        var spot = inbox.LatestHotspot.At;
        if (thread == 0 && spot != routed && spot != Vector2.Zero)
            world.Hotspot = Route.To(routed = spot, HotspotPath.Radius);
        for (var index = thread; index < bots.Length; index += threadCount)
        {
            if (Volatile.Read(ref bots[index]) is not { } bot) continue;
            try
            {
                bot.Client.HandlePackets();
                if (bot.IsPlaying) bot.Act(spot, bots);
            }
            catch (RpcException)
            {
                // Its connection closed; IsPlaying says so.
            }
        }

        var rest = 10 - (i32)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (rest > 0) Thread.Sleep(rest);
    }
}
