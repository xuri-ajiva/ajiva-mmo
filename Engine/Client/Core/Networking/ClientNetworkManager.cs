using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Numerics;
using Engine.Client.Core.Game;
using Engine.Client.Core.LayerSystem;
using Engine.Common.Core;
using Engine.Common.Core.Config;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Replay;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.Systems;
using Polly;

namespace Engine.Client.Core.Networking;

/// <summary>One game server connection. Its calls land on <see cref="ClientNetworkManager"/>, like every other's.</summary>
public sealed class ClientConnectionContext(LinkClient client, string endpoint)
{
    public LinkClient Client { get; } = client;
    public string Endpoint { get; } = endpoint;
    public IPlayerInput Input { get; } = client.GetProxy<IPlayerInput>();
    public ILatency Latency { get; } = client.GetProxy<ILatency>();
    public INetworkLatency NetworkLatency { get; } = client.GetProxy<INetworkLatency>();
    public IDestruction Destruction { get; } = client.GetProxy<IDestruction>();
}

/// <summary>
/// Maps raw game-server addresses received from <see cref="IGatewayClient.ServerList"/> into Link addresses this client
/// can dial (for example rewriting <c>127.0.0.1:54321</c> into a WebSocket proxy URL on browsers).
/// </summary>
public interface IGameServerEndpointResolver
{
    string Resolve(string serverEndpoint);
}

/// <summary>
/// Clean network manager that handles all client-server communication
/// Separates networking concerns from UI and game logic
/// </summary>
public partial class ClientNetworkManager(
    ILogger<ClientNetworkManager> logger,
    LinkEndpointFactory factory,
    ClientGameLogic gameLogic,
    Instrumentation instrumentation,
    ClientConfiguration clientConfiguration,
    PeriodicUpdater? updater = null,
    IGameServerEndpointResolver? endpointResolver = null,
    ClientDestruction? destruction = null)
    : IHostedLifecycleService
{
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan InitialAutoConnectRetryDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan MaxAutoConnectRetryDelay = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _stopping = new();
    private Task? _autoConnectTask;

    public GatewayHandler Gateway { get; private set; } = null!;
    public Guid ClientId { get; } = Guid.NewGuid();

    private ClientConnectionContext? _primaryContext;
    private readonly ConcurrentDictionary<string, ClientConnectionContext> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _connecting = new(StringComparer.OrdinalIgnoreCase);
    private i64 _lastPing;
    public string[] GameServerEndpoints { get; private set; } = [];
    public event Action<string[]>? ServerListChanged;

    public bool IsConnected => _primaryContext?.Client.IsConnected ?? false;
    /// <summary>The game servers this client is connected to, for a game's own calls.</summary>
    public IEnumerable<ClientConnectionContext> GameServers => _clients.Values.Where(context => context.Client.IsConnected);

    public i32 ConnectedGameServerCount => _clients.Values.Count(c => c.Client.IsConnected);
    public string RemoteEndPoint { get; private set; } = "Not connected";

    /// <summary>Round trip to the primary game server through both ends' game loops: input to reaction.</summary>
    public TimeSpan LastRtt = TimeSpan.Zero;

    /// <summary>Round trip to the primary game server over the network alone (<see cref="INetworkLatency"/>).</summary>
    public TimeSpan LastNetworkRtt => TimeSpan.FromTicks(Interlocked.Read(ref _lastNetworkRttTicks));

    private i64 _lastNetworkRttTicks;
    private Histogram<f64>? _rttMeter, _networkRttMeter;
    public readonly ClientGameLogic GameLogic = gameLogic;

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        Gateway = new GatewayHandler(logger, factory.CreateClient(), instrumentation, ClientId);
        _rttMeter = instrumentation.Meter?.CreateHistogram<f64>("client_network_rtt", "ms",
            "Round-trip time to the server, through the server's tick and the client's frame");
        _networkRttMeter = instrumentation.Meter?.CreateHistogram<f64>("client_network_rtt_direct", "ms",
            "Round-trip time to the server over the network alone");
        return Task.CompletedTask;
    }

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        if (updater is not null)
        {
            updater.RegisterUpdate(UpdateCycle.Update, cycle =>
            {
                if (cycle.Ticks % 1000 == 0)
                {
                    //Instrumentation.Instance = instrumentation;
                }

                PollGameConnections();

                if (cycle.Ticks % 1000 == 0)
                {
                    Instrumentation.Instance = null;
                }
            });
            updater.RegisterUpdate(UpdateCycle.Update, _ => PollGateway());
        }

        if (clientConfiguration is { AutoConnect: true, AutoConnectAddress: not null })
            _autoConnectTask = Task.Run(() => RunAutoConnect(_stopping.Token));
        _clockSyncTask = Task.Run(() => RunClockSync(_stopping.Token));
        return Task.CompletedTask;
    }

    /// <summary>Dispatches pending packets for both the gateway and all game server connections on the calling thread.</summary>
    public void Poll()
    {
        PollGateway();
        PollGameConnections();
    }

    private void PollGateway()
    {
        if (_replay is null) Gateway.Client.HandlePackets();
    }

    private void PollGameConnections()
    {
        using var activity = Instrumentation.NamedTrace("Client Packet Handling", ActivityKind.Client);
        if (_replay is not null)
        {
            using (_replayLock.EnterScope())
                _replay?.Poll();
        }
        else
        {
            foreach (var client in _clients.Values)
                client.Client.HandlePackets();
            PingPrimary();
        }
    }

    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        if (_autoConnectTask is not null)
            await _autoConnectTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (_clockSyncTask is not null)
            await _clockSyncTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        foreach (var client in _clients.Values.Select(context => context.Client).Where(client => client.IsConnected))
        {
            await Task.Run(client.DisconnectAsync, cancellationToken);
        }

        if (Gateway.Client.IsConnected)
        {
            await Task.Run(Gateway.Client.DisconnectAsync, cancellationToken);
        }
    }

    public async Task ConnectGame(string address, CancellationToken cancellationToken = default)
    {
        var dialAddress = endpointResolver?.Resolve(address) ?? address;
        if (Volatile.Read(ref _replayRun) is not null)
        {
            logger.LogInformation("Not connecting to {ServerAddress} while a replay runs", address);
            return;
        }

        if (_clients.TryGetValue(address, out var existingConnection) && existingConnection.Client.IsConnected)
        {
            logger.LogInformation(
                "Game Client is already connected to a server at {RemoteEndPoint}, Setting as primary",
                existingConnection.Client.RemoteEndPoint);
            _primaryContext = existingConnection;
            RemoteEndPoint = existingConnection.Client.RemoteEndPoint?.ToString() ?? dialAddress;
            return;
        }

        var context = new ClientConnectionContext(factory.CreateClient(), address);
        if (!_clients.TryAdd(address, context))
        {
            if (_clients.TryGetValue(address, out var current) && current.Client.IsConnected)
                return;
            _clients[address] = context;
        }

        if (_recorder is { } recorder)
            context.Client.Record(recorder, address);

        RemoteEndPoint = dialAddress;
        try
        {
            await Policy.Handle<Exception>()
                .WaitAndRetryAsync(10, _ => TimeSpan.FromSeconds(5))
                .ExecuteAsync(async ct => await context.Client.ConnectAsync(instrumentation, dialAddress, ct),
                    cancellationToken);
        }
        catch (OperationCanceledException)
        {
            _clients.TryRemove(address, out _);
            await context.Client.DisposeAsync();
            return;
        }
        catch (Exception e)
        {
            _clients.TryRemove(address, out _);
            await context.Client.DisposeAsync();
            logger.LogError(e, "Failed to connect to game server at {ServerAddress} (via {DialAddress})", address, dialAddress);
            return;
        }

        if (context.Client.IsConnected)
        {
            _primaryContext = context;
            RemoteEndPoint = context.Client.RemoteEndPoint?.ToString() ?? dialAddress;
        }
        else
        {
            _clients.TryRemove(address, out _);
            await context.Client.DisposeAsync();
            logger.LogError("Failed to connect to game server at {ServerAddress}", address);
        }
    }

    public async Task DisconnectGame()
    {
        foreach (var client in _clients.Values.Select(context => context.Client).Where(client => client.IsConnected))
        {
            await client.DisconnectAsync();
        }

        _clients.Clear();
        _primaryContext = null;
        RemoteEndPoint = "Not connected";
    }

    /// <summary>Connects to a listed game server unless that already happened or is under way.</summary>
    private void ConnectInBackground(string endpoint)
    {
        if (_clients.TryGetValue(endpoint, out var known) && known.Client.IsConnected) return;
        if (!_connecting.TryAdd(endpoint, true)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await ConnectGame(endpoint, _stopping.Token);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Could not connect to game server {ServerAddress}", endpoint);
            }
            finally
            {
                _connecting.TryRemove(endpoint, out _);
            }
        });
    }

    public Task ConnectToAllGameServers(CancellationToken cancellationToken = default) =>
        Task.WhenAll(GameServerEndpoints.Select(endpoint => ConnectGame(endpoint, cancellationToken)));

    public void SendPlayerUpdate(Vector3 position, Quaternion rotation, Vector3 velocity = default)
    {
        if (!IsConnected) return;

        foreach (var context in _clients.Values)
        {
            if (!context.Client.IsConnected) continue;
            try
            {
                context.Input.Move(new Position(position), new Rotation(rotation), velocity);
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
            primary.Latency.Ping(now);
            primary.NetworkLatency.Ping(now);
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

        var retryDelay = InitialAutoConnectRetryDelay;
        while (!cancellationToken.IsCancellationRequested)
        {
            // Paused while a replay runs; its end rejoins on its own.
            if (Volatile.Read(ref _replayRun) is { } replayRun)
            {
                await replayRun.Task.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                continue;
            }

            var disconnected = new TaskCompletionSource<LinkDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnDisconnected(LinkPeer _, LinkDisconnectInfo info) => disconnected.TrySetResult(info);
            Gateway.Client.Disconnected += OnDisconnected;
            try
            {
                using (var span = instrumentation.StartActivity(ActivityKind.Client))
                {
                    try
                    {
                        span?.AddEvent(new ActivityEvent("Connecting to server", DateTimeOffset.Now));
                        logger.LogInformation("Connecting client to server on {ServerAddress}",
                            clientConfiguration.AutoConnectAddress);
                        await Gateway.Client.ConnectAsync(instrumentation, clientConfiguration.AutoConnectAddress,
                            cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception e)
                    {
                        span?.AddException(e);
                        logger.LogWarning(e, "Failed to connect to server at {ServerAddress}; retrying in {Delay}",
                            clientConfiguration.AutoConnectAddress, retryDelay);
                        await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                        retryDelay = NextRetryDelay(retryDelay);
                        continue;
                    }

                    if (!Gateway.Client.IsConnected)
                    {
                        span?.AddEvent(new ActivityEvent("Failed to connect to server", DateTimeOffset.Now));
                        span?.SetStatus(ActivityStatusCode.Error);
                        await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                        retryDelay = NextRetryDelay(retryDelay);
                        continue;
                    }

                    retryDelay = InitialAutoConnectRetryDelay;
                    Gateway.Join();
                    span?.AddEvent(new ActivityEvent("Connected to server", DateTimeOffset.Now));
                    span?.SetStatus(ActivityStatusCode.Ok);
                }

                var info = await disconnected.Task.WaitAsync(cancellationToken);
                if (info.Reason == LinkDisconnectReason.LocalClose)
                    return;

                logger.LogWarning("Gateway connection lost ({Reason}); reconnecting in {Delay}", info, retryDelay);
                await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                retryDelay = NextRetryDelay(retryDelay);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            finally
            {
                Gateway.Client.Disconnected -= OnDisconnected;
            }
        }
    }

    private static TimeSpan NextRetryDelay(TimeSpan current)
        => TimeSpan.FromMilliseconds(Math.Min(current.TotalMilliseconds * 2, MaxAutoConnectRetryDelay.TotalMilliseconds));

    private volatile LinkRecorder? _recorder;
    private volatile LinkReplay? _replay;

    /// <summary>Set from the start of <see cref="BeginReplayAsync"/> to the end of <see cref="StopReplayAsync"/>.</summary>
    private TaskCompletionSource? _replayRun;

    /// <summary>Taken around dispatching the replay, so none of its calls lands after <see cref="StopReplayAsync"/> cleared the world.</summary>
    private readonly Lock _replayLock = new();

    /// <summary>The game servers connected when the replay started, reconnected when it stops.</summary>
    private string[] _replayInterrupted = [];

    /// <summary>The running capture, if any.</summary>
    public LinkRecorder? Capture => _recorder;

    /// <summary>
    /// The running replay, if any. It is dispatched from the update loop into a cleared world. The game connections
    /// are closed while it runs and no new ones are made; the gateway stays connected but isn't read.
    /// </summary>
    public LinkReplay? Replay => _replay;

    /// <summary>Records the gateway and every game server connection, now and later ones, into <paramref name="path"/>.</summary>
    public void BeginCapture(string path)
    {
        if (_recorder is not null || Volatile.Read(ref _replayRun) is not null) return;
        var recorder = LinkRecorder.Create(path);
        _recorder = recorder;
        Gateway.Client.Record(recorder, "gateway");
        foreach (var context in _clients.Values)
            context.Client.Record(recorder, context.Endpoint);
        logger.LogInformation("Capturing network calls to {Path}", path);
    }

    public async Task StopCaptureAsync()
    {
        if (_recorder is not { } recorder) return;
        _recorder = null;
        Gateway.Client.Record(null, "gateway");
        foreach (var context in _clients.Values)
            context.Client.Record(null, context.Endpoint);
        await recorder.DisposeAsync();
        logger.LogInformation("Captured {Calls} network calls", recorder.CallCount);
    }

    /// <summary>
    /// Plays <paramref name="path"/> back on the recorded schedule; see <see cref="Replay"/>. Closes the game
    /// connections first: unread, their calls would pile up until the servers cut this client off, and the world the
    /// replay leaves behind isn't what the servers think this client has. Auto-connect waits until the replay stops.
    /// </summary>
    /// <exception cref="InvalidDataException">Not a recording this build can read.</exception>
    public async Task BeginReplayAsync(string path)
    {
        var run = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_recorder is not null || Interlocked.CompareExchange(ref _replayRun, run, null) is not null) return;

        LinkReplay replay;
        try
        {
            await using var file = File.OpenRead(path);
            var buffer = new MemoryStream();
            await file.CopyToAsync(buffer);
            buffer.Position = 0;
            replay = factory.LoadReplay(buffer);
        }
        catch
        {
            Volatile.Write(ref _replayRun, null);
            run.TrySetResult();
            throw;
        }

        _replayInterrupted = [.. _clients.Values.Where(c => c.Client.IsConnected).Select(c => c.Endpoint)];
        await DisconnectGame();
        GameLogic.ClearEntities();
        replay.Start(realTime: true);
        _replay = replay;
        logger.LogInformation("Replaying {Calls} calls from {Path}", replay.DispatchCount, path);
    }

    /// <summary>
    /// Ends the replay, clears what it left in the world and rejoins: the gateway sends the level and server list
    /// again, and the game servers that were connected before send fresh chunk baselines.
    /// </summary>
    public async Task StopReplayAsync()
    {
        if (Volatile.Read(ref _replayRun) is not { } run || _replay is null) return;
        using (_replayLock.EnterScope())
            _replay = null;
        GameLogic.ClearEntities();

        var endpoints = _replayInterrupted;
        _replayInterrupted = [];
        Volatile.Write(ref _replayRun, null);
        run.TrySetResult();
        logger.LogInformation("Replay stopped; rejoining {Servers} game servers", endpoints.Length);

        if (Gateway.Client.IsConnected)
        {
            try
            {
                Gateway.Join();
            }
            catch (RpcException e) when (e is RpcConnectionClosedException or RpcSystemNotAvailableException)
            {
                logger.LogDebug(e, "Could not rejoin through the gateway");
            }
        }

        await Task.WhenAll(endpoints.Select(endpoint => ConnectGame(endpoint)));
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken)
    {
        _stopping.Dispose();
        return Task.CompletedTask;
    }
}