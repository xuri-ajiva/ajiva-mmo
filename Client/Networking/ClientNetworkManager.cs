using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Numerics;
using Client.Game;
using Client.LayerSystem;
using Common;
using Common.Config;
using Common.Ecs;
using Common.Networking;
using Common.Networking.AjivaQuic;
using Common.Networking.AjivaQuic.ReplaySystem;
using Common.Networking.Rpc;
using Common.Rpc;
using Common.Systems;
using Polly;

namespace Client.Networking;

/// <summary>One game server connection. Its calls land on <see cref="ClientNetworkManager"/>, like every other's.</summary>
public sealed class ClientConnectionContext(QClient client, string endpoint)
{
    public QClient Client { get; } = client;
    public string Endpoint { get; } = endpoint;
    public IPlayerInput Input { get; } = client.GetProxy<IPlayerInput>();
    public ILatency Latency { get; } = client.GetProxy<ILatency>();
}

/// <summary>
/// Clean network manager that handles all client-server communication
/// Separates networking concerns from UI and game logic
/// </summary>
public partial class ClientNetworkManager(
    ILogger<ClientNetworkManager> logger,
    QFactory factory,
    ClientGameLogic gameLogic,
    Instrumentation instrumentation,
    PeriodicUpdater updater,
    ClientConfiguration clientConfiguration)
    : IHostedLifecycleService
{
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(1);

    public GatewayHandler Gateway { get; private set; } = null!;
    public Guid ClientId { get; } = Guid.NewGuid();

    private ClientConnectionContext? _primaryContext;
    private readonly ConcurrentBag<ClientConnectionContext> _clients = [];
    private i64 _lastPing;
    public string[] GameServerEndpoints { get; private set; } = [];

    public bool IsConnected => _primaryContext?.Client.IsConnected ?? false;
    public string RemoteEndPoint { get; private set; } = "Not connected";

    public TimeSpan LastRtt = TimeSpan.Zero;
    private Histogram<f64>? _rttMeter;
    public readonly ClientGameLogic GameLogic = gameLogic;

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        Gateway = new GatewayHandler(logger, factory.CreateClient(), instrumentation, ClientId);
        _rttMeter = instrumentation.Meter?.CreateHistogram<f64>("client_network_rtt", "ms",
            "Round-trip time to the server");
        return Task.CompletedTask;
    }

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        updater.RegisterUpdate(UpdateCycle.Update, cycle =>
        {
            if (cycle.Ticks % 1000 == 0)
            {
                //Instrumentation.Instance = instrumentation;
            }

            using var activity = Instrumentation.NamedTrace("Client Packet Handling", ActivityKind.Client);
            foreach (var client in _clients)
                client.Client.HandlePackets();
            PingPrimary();

            if (cycle.Ticks % 1000 == 0)
            {
                Instrumentation.Instance = null;
            }
        });
        updater.RegisterUpdate(UpdateCycle.Update, _ => Gateway.Client.HandlePackets());
        return RunAutoConnect(cancellationToken);
    }

    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        foreach (var client in _clients.Select(context => context.Client).Where(client => client.IsConnected))
        {
            await Task.Run(client.DisconnectAsync, cancellationToken);
        }

        if (Gateway.Client.IsConnected)
        {
            await Task.Run(Gateway.Client.DisconnectAsync, cancellationToken);
        }
    }

    public async Task ConnectGame(string address)
    {
        var existingConnection = _clients.FirstOrDefault(context => context.Endpoint == address);

        if (existingConnection is { Client.IsConnected: true })
        {
            logger.LogInformation(
                "Game Client is already connected to a server at {RemoteEndPoint}, Setting as primary",
                existingConnection.Client.RemoteEndPoint);
            //await existingConnection.Client.DisconnectAsync();
            _primaryContext = existingConnection;
            RemoteEndPoint = existingConnection.Client.RemoteEndPoint?.ToString() ?? "Unknown";
            return;
        }

        existingConnection = new ClientConnectionContext(factory.CreateClient(), address);

        RemoteEndPoint = address;
        await Policy.Handle<Exception>()
            .WaitAndRetryAsync(10, _ => TimeSpan.FromSeconds(5))
            .ExecuteAsync(async ct => await existingConnection.Client.ConnectAsync(instrumentation, address, ct),
                CancellationToken.None);
        if (existingConnection.Client.IsConnected)
        {
            _clients.Add(existingConnection);
            _primaryContext = existingConnection;
            RemoteEndPoint = existingConnection.Client.RemoteEndPoint?.ToString() ?? "Unknown";
        }
        else
        {
            logger.LogError("Failed to connect to game server at {ServerAddress}", address);
        }
    }

    public async Task DisconnectGame()
    {
        foreach (var client in _clients.Select(context => context.Client).Where(client => client.IsConnected))
        {
            await client.DisconnectAsync();
        }

        _clients.Clear();
        RemoteEndPoint = "Not connected";
    }

    public async Task ConnectToAllGameServers()
    {
        foreach (var serverEndpoint in GameServerEndpoints)
        {
            await ConnectGame(serverEndpoint);
            await Task.Delay(100);
        }
    }

    public void SendPlayerUpdate(Vector3 position, Quaternion rotation)
    {
        if (!IsConnected) return;

        foreach (var context in _clients)
        {
            try
            {
                context.Input.Move(null!, new Position(position), new Rotation(rotation));
            }
            catch (RpcException e) when (e is RpcConnectionClosedException or RpcSystemNotAvailableException)
            {
                logger.LogDebug(e, "Could not send movement to {Server}", context.Endpoint);
            }
        }
    }

    /// <summary>Measures the round trip to the primary game server, on our own clock; see <see cref="Pong"/>.</summary>
    private void PingPrimary()
    {
        if (_primaryContext is not { Client.IsConnected: true } primary) return;
        var now = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(_lastPing, now) < PingInterval) return;
        _lastPing = now;
        try
        {
            primary.Latency.Ping(null!, now);
        }
        catch (RpcException e) when (e is RpcConnectionClosedException or RpcSystemNotAvailableException)
        {
            logger.LogDebug(e, "Could not ping {Server}", primary.Endpoint);
        }
    }


    private async Task RunAutoConnect(CancellationToken cancellationToken)
    {
        if (clientConfiguration is not { AutoConnect: true, AutoConnectAddress: not null })
            return;

        while (!Gateway.Client.IsConnected && !cancellationToken.IsCancellationRequested)
        {
            using var span = instrumentation.StartActivity(ActivityKind.Client);
            try
            {
                span?.AddEvent(new ActivityEvent("Connecting to server", DateTimeOffset.Now));
                await Task.Delay(1000, cancellationToken);
                logger.LogInformation("Connecting client to server on {ServerAddress}",
                    clientConfiguration.AutoConnectAddress);
                await Gateway.Client.ConnectAsync(instrumentation, clientConfiguration.AutoConnectAddress,
                    cancellationToken);
                while (Gateway.Client.State == ConnectionState.Connecting)
                {
                    await Task.Delay(100, cancellationToken);
                }
            }
            catch (Exception e)
            {
                span?.AddException(e);
                logger.LogError(e, "Failed to connect to server at {ServerAddress}",
                    clientConfiguration.AutoConnectAddress);
                break;
            }

            if (Gateway.Client.IsConnected)
            {
                Gateway.Join();
                span?.AddEvent(new ActivityEvent("Connected to server", DateTimeOffset.Now));
                span?.SetStatus(ActivityStatusCode.Ok);
            }
            else
            {
                span?.AddEvent(new ActivityEvent("Failed to connect to server", DateTimeOffset.Now));
                span?.SetStatus(ActivityStatusCode.Error);
            }
        }
    }

    // PROTOTYPE: capture and replay are off until they are rebuilt at dispatch level (migration step 6). Capturer
    // stays null, so the editor's widget shows "not capturing".
    internal NetworkPacketCapturer? Capturer;
    public bool HasPacketCaptureOrReplay => Capturer is not null;

    public void BeginCapture() => logger.LogWarning("Network capture is not available until replay moves to RPC dispatch");

    public Task SaveCapture(string filename) => Task.CompletedTask;

    public ValueTask BeginReplay(string filename)
    {
        logger.LogWarning("Network replay is not available until replay moves to RPC dispatch");
        return ValueTask.CompletedTask;
    }

    public void StopReplay()
    {
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}