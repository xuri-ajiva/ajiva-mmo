using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using Engine.Common.Core;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Common.Core.Systems;
using Engine.Interception;
using Engine.Server.Core;
using Engine.Server.Core.Management;
using Engine.Server.Core.Rpc;
using Engine.Server.GameServer;
using Engine.Server.GameServer.Systems;
using Engine.Server.GameServer.Visibility;

namespace Engine.Server.GameServer.Border;

/// <summary>
/// This worker's connections to its neighbours and what runs over them (<see cref="Handover"/>). It dials every worker
/// whose region touches its own, corners included, and only calls on the connections it dialled; the ones neighbours
/// dial end at the <see cref="ManagementSystem"/>, in a <see cref="BorderInbox"/>.
/// </summary>
[ExcludeFromInterception]
public sealed class BorderSystem : IServerSystem, IBorderPeers, IAsyncDisposable
{
    /// <summary>How often the connections are compared with the cluster map.</summary>
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>Only checked in the handshake; every attempt mints a new one.</summary>
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan DialTimeout = TimeSpan.FromSeconds(5);

    private sealed class Neighbour(LinkClient client, string address)
    {
        public LinkClient Client { get; } = client;
        public string Address { get; } = address;

        /// <summary>Null until the neighbour was told who calls.</summary>
        public volatile IBorder? Border;

        /// <summary>Counts connections; set before <see cref="Border"/>.</summary>
        public i32 Connection;
    }

    private readonly ILogger<BorderSystem> _logger;
    private readonly LinkEndpointFactory _factory;
    private readonly Instrumentation _instrumentation;
    private readonly ClusterStateCache _cluster;
    private readonly GameServerInstanceConfig _config;
    private readonly NServerEcs _world;
    private readonly ViewSettings _view;
    private readonly ILinkTokenIssuer? _tokens;
    private readonly ConcurrentDictionary<ServerId, Neighbour> _neighbours = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<BorderNeighbour> _linked = [];
    private readonly List<NetEntId> _from = [], _to = [];
    private NetworkSystem _network = null!;
    private StructureSystem _structures = null!;
    private PhysicsSystem _physics = null!;
    private Task _dialling = Task.CompletedTask;

    public BorderSystem(ILogger<BorderSystem> logger, LinkEndpointFactory factory, Instrumentation instrumentation,
        ClusterStateCache cluster, GameServerInstanceConfig config, NServerEcs world, ViewSettings view,
        ServerMetrics metrics, ILinkTokenIssuer? tokens = null)
    {
        _logger = logger;
        _factory = factory;
        _instrumentation = instrumentation;
        _cluster = cluster;
        _config = config;
        _world = world;
        _view = view;
        _tokens = tokens;
        Handover = new BorderHandover(world, config.Id, this, () => _physics.Physics, () => _structures.Destructibles, metrics, logger);
    }

    public BorderHandover Handover { get; }

    public Task InitializeAsync(ISystemManager manager, CancellationToken token = default)
    {
        _network = manager.GetSystem<NetworkSystem>()!;
        _structures = manager.GetSystem<StructureSystem>()!;
        _physics = manager.GetSystem<PhysicsSystem>()!;
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken token = default)
    {
        _dialling = Task.Run(() => FollowMapAsync(_stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public void Tick(UpdateInfo info)
    {
        using var trace = Instrumentation.NamedTrace("Border");
        var (tick, deltaTime) = (info.Ticks, info.DeltaTime);
        _world.DoLocked(() => Handover.Tick(tick, deltaTime));
    }

    public ServerId OwnerOf(ChunkCoord chunk) =>
        _cluster.ClusterMap.TryGetChunkOwner(chunk, out var owner) ? owner : ServerId.Invalid;

    public bool Exists(ServerId server) => _cluster.ServerMap.TryGetServer(server, out _);

    public IBorder? LinkTo(ServerId server) =>
        _neighbours.TryGetValue(server, out var neighbour) && neighbour.Client.IsConnected ? neighbour.Border : null;

    public IReadOnlyList<BorderNeighbour> Linked
    {
        get
        {
            _linked.Clear();
            foreach (var (server, neighbour) in _neighbours)
            {
                if (neighbour.Border is { } border && neighbour.Client.IsConnected &&
                    _cluster.ClusterMap.GetServerRegion(server, out var region))
                    _linked.Add(new BorderNeighbour(server, region.Area, border, neighbour.Connection));
            }

            return _linked;
        }
    }

    public void Transferred(u64 tick, IReadOnlyList<Transfer> transfers)
    {
        foreach (var player in _network._connectionContexts.Values)
        {
            _from.Clear();
            _to.Clear();
            foreach (var transfer in transfers)
            {
                if (_view.Distance(player.View.Chunk, transfer.Chunk) > _view.KeepRange) continue;
                _from.Add(transfer.From);
                _to.Add(transfer.To);
            }

            if (_from.Count == 0) continue;
            try
            {
                player.World.Transferred(tick, CollectionsMarshal.AsSpan(_from), CollectionsMarshal.AsSpan(_to));
            }
            catch (RpcException e)
            {
                _logger.LogDebug(e, "Could not tell {Player} about {Count} handovers", player, _from.Count);
            }
        }
    }

    /// <summary>Keeps one connection to every neighbour that is ready, and none to others.</summary>
    private async Task FollowMapAsync(CancellationToken token)
    {
        if (_tokens is null)
        {
            _logger.LogWarning("No token key configured, so there are no connections to other workers");
            return;
        }

        while (!token.IsCancellationRequested)
        {
            try
            {
                var wanted = FindNeighbours();
                foreach (var (server, neighbour) in _neighbours)
                {
                    if (wanted.TryGetValue(server, out var address) && address == neighbour.Address) continue;
                    _neighbours.TryRemove(server, out _);
                    await neighbour.Client.DisposeAsync();
                    _logger.LogInformation("Dropped the connection to {Server}: it is no neighbour any more", server);
                }

                await Task.WhenAll(wanted.Select(entry => DialAsync(entry.Key, entry.Value, token)));
                await Task.Delay(CheckInterval, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Could not follow the cluster map; trying again");
                await Task.Delay(CheckInterval, CancellationToken.None);
            }
        }
    }

    private Dictionary<ServerId, string> FindNeighbours()
    {
        var area = _config.InitialRegion.Area;
        var (pos, extent) = (area.Pos, area.Extent);
        // Grown by a chunk, so regions that only share an edge or a corner count too.
        var around = new HyperAreaCoord(new ChunkCoord(pos.X - 1, pos.Y - 1, pos.Z - 1, pos.Level),
            new ChunkExtent(extent.X + 2, extent.Y + 2, extent.Z + 2, extent.Level));
        var found = new Dictionary<ServerId, string>();
        foreach (var region in _cluster.ClusterMap.ExportAssignments())
        {
            if (region.ServerId == _config.Id || around.Intersect(region.Area).IsEmpty) continue;
            if (!_cluster.ServerMap.TryGetServer(region.ServerId, out var server) || !server.IsReady ||
                server.ManagementPort == 0 || !IPAddress.TryParse(server.Address, out var address)) continue;
            found[region.ServerId] =
                LinkAddress.From(LinkTransports.DefaultScheme, new IPEndPoint(address, server.ManagementPort)).ToString();
        }

        return found;
    }

    private async Task DialAsync(ServerId server, string address, CancellationToken token)
    {
        var neighbour = _neighbours.GetOrAdd(server, _ => new Neighbour(_factory.CreateClient(), address));
        if (neighbour.Client.IsConnected && neighbour.Border is not null) return;
        neighbour.Border = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(DialTimeout);
            neighbour.Client.AccessToken = _tokens!.Issue(new LinkTokenClaims(LinkRole.Cluster, []), TokenLifetime);
            await neighbour.Client.ConnectAsync(_instrumentation, address, timeout.Token);
            var border = neighbour.Client.GetProxy<IBorder>();
            border.Open(_config.Id);
            neighbour.Connection++;
            neighbour.Border = border;
            _logger.LogInformation("Connected to neighbour {Server} at {Address}", server, address);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            _logger.LogWarning(e, "Could not connect to neighbour {Server} at {Address}; trying again", server, address);
        }
    }

    public async Task StopAsync(CancellationToken token = default)
    {
        await _stopping.CancelAsync();
        await _dialling.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        foreach (var neighbour in _neighbours.Values) await neighbour.Client.DisposeAsync();
        _neighbours.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _stopping.Dispose();
    }
}
