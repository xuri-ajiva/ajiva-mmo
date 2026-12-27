using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Physics;
using Engine.Common.Core.Systems;
using Microsoft.Extensions.Logging;
using Engine.Server.GameServer;
using Engine.Server.Core;
using Engine.Server.GameServer.Games;
using Engine.Server.GameServer.Systems;

namespace AimArena.Server;

/// <summary>
/// Connects the arena's rules (<see cref="ArenaGame"/>) to the server: its players' connections and calls, its level's
/// pressure plates and the targets' prefabs.
/// </summary>
/// <remarks>
/// The level has triggers for the game: one called <see cref="DropArea"/> where targets start, one called
/// <see cref="StartArea"/> where players do, and plates called <c>plate:rifle</c> and so on.
/// </remarks>
public sealed class ArenaSystem(NServerEcs world, GameServerInstanceConfig config, ILogger<ArenaSystem> logger, IAssetSource? assets = null)
    : IGameSystem, IPlayerRpc, IPlayerListener, ITriggerListener, IAssetRevisionListener
{
    public const string DropArea = "drop", StartArea = "start", PlatePrefix = "plate:";

    /// <summary>From the middle of the player's capsule, which it reports, to its eye.</summary>
    private static readonly Vector3 Eye = new(0, 0.75f, 0);

    private static readonly (string Key, f32 Weight)[] TargetPrefabs =
        [("target-crate", 4), ("target-stone", 3), ("target-glass", 3), ("target-glow-ball", 1), ("target-glow-box", 1)];

    private readonly Dictionary<LinkServerConnection, ArenaPlayer> _players = [];

    /// <summary>Those that came before the level was loaded, so before there was a place to start.</summary>
    private readonly List<ConnectionContext> _waiting = [];

    private readonly TargetSpawner _spawner = new(world, new Random());
    private readonly CancellationTokenSource _stopping = new();
    private NetworkSystem _network = null!;
    private PhysicsSystem _physics = null!;
    private ArenaGame _game = null!;

    /// <summary>The server's part of one player's calls.</summary>
    private sealed class Calls(ArenaSystem arena, LinkServerConnection connection) : IArenaPlayer
    {
        public void Fire(f64 tick, Weapon weapon, u32 shot, Vector3 from, Vector3 aim)
        {
            if (arena._players.TryGetValue(connection, out var player)) arena._game.Fire(player, tick, weapon, shot, from, aim);
        }
    }

    public void AddTo(LinkServer server) => server
        .Serve<IArenaPlayer>(NetworkSystem.PlayerRoles, connection => new Calls(this, connection))
        .Calls<IArenaClient>(NetworkSystem.PlayerRoles);

    public Task InitializeAsync(ISystemManager manager, CancellationToken token = default)
    {
        _network = manager.GetSystem<NetworkSystem>()!;
        _physics = manager.GetSystem<PhysicsSystem>()!;
        _game = new ArenaGame(world, _physics.Physics, (f32)config.TickSchedule.Interval.TotalSeconds, logger);
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken token = default)
    {
        if (assets is null)
        {
            logger.LogWarning("The arena has no targets: the worker has no asset server");
            return Task.CompletedTask;
        }

        assets.Follow(this);
        OnRevision(0, null);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken token = default)
    {
        assets?.Unfollow(this);
        await _stopping.CancelAsync();
    }

    public void OnRevision(u64 revision, IReadOnlySet<AssetId>? changed)
    {
        if (changed is null || TargetPrefabs.Any(target => changed.Contains(IdOf(target.Key))))
            _ = Task.Run(() => LoadTargetsAsync(assets!, _stopping.Token));
    }

    private static AssetId IdOf(string prefab) => AssetId.FromKey($"{prefab}/prefab");

    private async Task LoadTargetsAsync(IAssetSource source, CancellationToken token)
    {
        List<(PrefabData, f32)> targets = [];
        foreach (var (key, weight) in TargetPrefabs)
        {
            try
            {
                targets.Add(((await PrefabAssets.LoadAsync(source, IdOf(key), 0, token)).Prefab, weight));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogError(e, "The arena has no {Target}: its prefab could not be loaded", key);
            }
        }

        logger.LogInformation("The arena has {Targets} kinds of targets", targets.Count);
        world.DoLocked(() => _spawner.Targets = targets);
    }

    public void Tick(UpdateInfo info)
    {
        var (tick, deltaTime) = (info.Ticks, info.DeltaTime);
        world.DoLocked(() =>
        {
            LetIn();
            foreach (var context in _network.Players)
                if (_players.TryGetValue(context.Connection, out var player)) player.Eye = context.Position.Value + Eye;
            _game.Tick(tick);
            if (Find(DropArea) is { } area) _spawner.Tick(deltaTime, area);
        });
    }

    public void Joined(ConnectionContext player) => _waiting.Add(player);

    public void Left(ConnectionContext player)
    {
        _waiting.Remove(player);
        if (_players.Remove(player.Connection, out var left)) _game.Leave(left);
    }

    private void LetIn()
    {
        if (_physics.Level is null) return;
        foreach (var context in _waiting)
        {
            var (feet, yaw) = PickStart();
            var player = _game.Join(context.Connection.GetProxy<IArenaClient>(), feet, yaw);
            _players[context.Connection] = player;
            logger.LogInformation("{Client} is player {Player}", context, player.Number);
        }

        _waiting.Clear();
    }

    /// <summary>Somewhere on the start area's floor, looking at what falls.</summary>
    private (Vector3 Feet, f32 Yaw) PickStart()
    {
        if (Find(StartArea) is not { } start) return (Vector3.Zero, 0);
        var place = new Vector3(Random.Shared.NextSingle() - 0.5f, -0.5f, Random.Shared.NextSingle() - 0.5f) * start.Size;
        var feet = start.Position + Vector3.Transform(place, start.Rotation);
        var ahead = (Find(DropArea)?.Position ?? feet + Vector3.UnitX) - feet;
        return (feet, MathF.Atan2(ahead.Z, ahead.X) * 180 / MathF.PI);
    }

    private LevelTriggerVolume? Find(string trigger) => _physics.Level?.Triggers.FirstOrDefault(volume => volume.Name == trigger);

    public bool Watches(LevelTriggerVolume trigger)
    {
        if (!trigger.Name.StartsWith(PlatePrefix, StringComparison.Ordinal)) return false;
        if (TryGetWeapon(trigger, out _)) return true;
        logger.LogError("The plate {Trigger} is for no weapon there is", trigger.Name);
        return false;
    }

    public void Entered(LevelTriggerVolume trigger, EntityId entity)
    {
        foreach (var context in _network.Players)
        {
            if (context.PrimaryEntity != entity || !_players.TryGetValue(context.Connection, out var player)) continue;
            if (TryGetWeapon(trigger, out var weapon)) _game.Give(player, weapon);
        }
    }

    public void Left(LevelTriggerVolume trigger, EntityId entity)
    {
    }

    private static bool TryGetWeapon(LevelTriggerVolume plate, out Weapon weapon) =>
        Enum.TryParse(plate.Name.AsSpan(PlatePrefix.Length), ignoreCase: true, out weapon) && WeaponStats.Exists(weapon);
}
