using System.Numerics;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Common.Core.Systems;
using Microsoft.Extensions.Logging;
using Engine.Server.GameServer;
using Engine.Server.Core;
using Engine.Server.GameServer.Games;
using Engine.Server.GameServer.Systems;

namespace Tidepool.Server;

/// <summary>Connects the rules (<see cref="TideWater"/>, <see cref="TideLedger"/>) to the server: its players, their calls and its ticks.</summary>
public sealed class TideSystem : IGameSystem, IPlayerRpc, IPlayerListener, ITideAudience
{
    private readonly NServerEcs _world;
    private readonly RpcBroadcast<ITideClient> _broadcast;
    private readonly TideWater _water;
    private readonly Dictionary<LinkServerConnection, ConnectionContext> _connected = [];
    private readonly Dictionary<LinkServerConnection, TidePlayer> _players = [];

    /// <summary>Those that want to take part, and the names they gave.</summary>
    private readonly Dictionary<LinkServerConnection, string> _entering = [];

    public TideSystem(NServerEcs world, GameServerInstanceConfig config, RpcSystemRegistry registry, ILogger<TideSystem> logger)
    {
        _world = world;
        if (!config.InitialRegion.Area.Contains(ChunkOf(Vector2.Zero)) || !config.InitialRegion.Area.Contains(ChunkOf(new Vector2(TideWorld.Size - 1))))
            logger.LogError("This server has only {Region} of the world, and players can't go from one server to another yet", config.InitialRegion.Area);
        _broadcast = new RpcBroadcast<ITideClient>(registry, logger);
        var random = new SplitMix((u64)Random.Shared.NextInt64());
        _water = new TideWater(world, this, new TideLedger(this, random), config.WorldSeed, random);
    }

    private ChunkCoord ChunkOf(Vector2 at) => _world.Grid.GetChunkCoord(TideWorld.ToWorld(at), 0);

    /// <summary>The server's part of one player's calls.</summary>
    private sealed class Calls(TideSystem tide, LinkServerConnection connection) : ITidePlayer
    {
        private TideWater Water => tide._water;

        public void Enter(string name)
        {
            if (!tide._players.ContainsKey(connection)) tide._entering[connection] = name;
        }

        public void Steer(u32 number, Vector2 direction)
        {
            if (Player is { } player) Water.Steer(player, number, direction);
        }

        public void Board(Craft craft) => Do(TideAction.Board, player => Water.Board(player, craft));
        public void Use(u32 number) => Do(TideAction.Use, player => Water.Use(player, number));
        public void Cast(Vector2 at) => Do(TideAction.Cast, player => Water.Cast(player, at));
        public void Hook() => Do(TideAction.Hook, player => Water.Hook(player));

        public void EndFight(ReadOnlySpan<u16> toggles)
        {
            if (Player is { } player) Answer(player, TideAction.EndFight, Water.EndFight(player, toggles));
        }

        public void Sell() => Do(TideAction.Sell, player => Water.Sell(player));
        public void BuyBoat(u8 level) => Do(TideAction.BuyBoat, player => Water.BuyBoat(player, level));
        public void OpenBox(u8 tier) => Do(TideAction.OpenBox, player => Water.OpenBox(player, tier));
        public void Pick(u8 card) => Do(TideAction.Pick, player => Water.Pick(player, card));
        public void Say(string text) => Do(TideAction.Say, player => Water.Say(player, text));

        public void WhoAre(ReadOnlySpan<u32> ids)
        {
            if (Player is not { } player) return;
            var wanted = new HashSet<u32>(ids[..Math.Min(ids.Length, 256)].ToArray());
            var known = Water.Players.Where(other => wanted.Contains(other.Id)).ToArray();
            player.Client.TryCall(client => client.Names([.. known.Select(other => other.Id)], [.. known.Select(other => other.Name)]));
        }

        private TidePlayer? Player => tide._players.GetValueOrDefault(connection);

        private void Do(TideAction action, Func<TidePlayer, Refusal?> act)
        {
            if (Player is { } player) Answer(player, action, act(player));
        }

        private static void Answer(TidePlayer player, TideAction action, Refusal? refusal)
        {
            if (refusal is { } why) player.Client.TryCall(client => client.Refused(action, why));
        }
    }

    public void AddTo(LinkServer server) => server
        .Serve<ITidePlayer>(NetworkSystem.PlayerRoles, connection => new Calls(this, connection))
        .Calls<ITideClient>(NetworkSystem.PlayerRoles);

    public void Joined(ConnectionContext player) => _connected[player.Connection] = player;

    public void Left(ConnectionContext player)
    {
        _connected.Remove(player.Connection);
        _entering.Remove(player.Connection);
        if (_players.Remove(player.Connection, out var left)) _water.Leave(left);
    }

    public void Tick(UpdateInfo info)
    {
        var tick = info.Ticks;
        _world.DoLocked(() =>
        {
            LetIn();
            _water.Tick(tick);
        });
    }

    private void LetIn()
    {
        foreach (var (connection, name) in _entering)
        {
            if (!_connected.TryGetValue(connection, out var context)) continue;
            // Removing while enumerating a Dictionary is allowed.
            _entering.Remove(connection);
            var player = _water.Join(connection.GetProxy<ITideClient>(), name);
            _players[connection] = player;
            context.Control(player.Entity);
        }
    }

    public void TellAll(Action<ITideClient> call) => _broadcast.Tell(_players.Keys, call);

    public void TellAround(TidePlayer player, Action<ITideClient> call) => _broadcast.Tell(
        _players.Where(other => Vector2.Distance(other.Value.At, player.At) <= TideWorld.ViewRange).Select(other => other.Key), call);
}
