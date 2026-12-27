using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Games;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Physics;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Server.GameServer.Visibility;

namespace Engine.Server.GameServer;

/// <summary>
/// One player on a game server, and that connection's implementation of the player systems (one object per
/// connection, see <see cref="Systems.NetworkSystem"/>). Calls are dispatched from the tick under the world lock, and
/// everything else only touches it under that lock too.
/// </summary>
public sealed class ConnectionContext(LinkServerConnection connection, NServerEcs world, ServerId serverId, ILogger logger)
    : IPlayerInput, ILatency
{
    /// <summary>Displacements larger than this in one update are treated as teleports and impart no push.</summary>
    private const f32 MaxPushStep = 2.5f;

    /// <summary>Upper bound on client-reported player speed used for kinematic pushing (m/s).</summary>
    private const f32 MaxPlayerSpeed = 12f;

    /// <summary>Matches <see cref="CharacterSettings"/> (radius 0.3 m, total height 1.8 m -> half-height 0.6 m).</summary>
    private static readonly Vector3 PlayerCapsuleSize = new(0.3f, 0.6f, 0);

    /// <summary>The chunks the client has; see <see cref="Systems.ChunkSystem"/>.</summary>
    public ChunkViewer View { get; } = new();

    /// <summary>Whether it keeps up with them.</summary>
    public SendBacklog Backlog { get; } = new();

    /// <summary>Goes when the player does.</summary>
    public EntityId PrimaryEntity { get; set; } = EntityId.Invalid;

    /// <summary>Whether the game made and moves the player's entity (<see cref="Control"/>).</summary>
    private bool _controls;

    /// <summary>
    /// The Position for the client, dictates which chunks are loaded around this position.
    /// </summary>
    public Position Position;

    public LinkServerConnection Connection { get; } = connection;

    public IWorldStream World { get; } = connection.GetProxy<IWorldStream>();
    public ILatencyClient Latency { get; } = connection.GetProxy<ILatencyClient>();

    public void Kick() => _ = Connection.DisconnectAsync(LinkCodes.Kicked);

    /// <summary>
    /// Makes an entity of the game the player's own, for a game whose players don't move themselves
    /// (<see cref="PlayerSettings.MoveThemselves"/>). The player sees the world from where the entity is.
    /// </summary>
    /// <param name="entity">Is placed already (<see cref="NServerEcs.Place"/>). Whoever had it before is deleted.</param>
    public void Control(EntityId entity)
    {
        if (world.IsAlive(PrimaryEntity) && PrimaryEntity != entity)
        {
            world.Players.Remove(PrimaryEntity);
            world.DeleteEntity(PrimaryEntity);
        }

        world.Players.Add(entity);
        (PrimaryEntity, _controls) = (entity, true);
        TrySendOwnEntity(new NetEntId(serverId, entity));
    }

    /// <summary>What a player reports itself stays as it said.</summary>
    internal void FollowOwnEntity()
    {
        if (_controls && world.IsAlive(PrimaryEntity)) Position = world.Position.Get(PrimaryEntity);
    }

    public void Move(Position position, Rotation rotation, Vector3 velocity)
    {
        Position.Value = position.Value;
        Position.Level = position.Level;

        world.ChunkFor(position, out var outside);
        if (outside)
        {
            if (world.IsAlive(PrimaryEntity))
            {
                world.Players.Remove(PrimaryEntity);
                world.Strays.Remove(PrimaryEntity);
                world.DeleteEntity(PrimaryEntity);
                PrimaryEntity = EntityId.Invalid;
                TrySendOwnEntity(new NetEntId(serverId, EntityId.Invalid));
            }

            return;
        }

        var clampedVelocity = ClampSpeed(velocity);
        var uprightRotation = YawOnly(rotation.Value);

        if (!world.IsAlive(PrimaryEntity))
        {
            var id = world.CreateEntity(world.GroupAt(position.Value, position.Level));
            world.Position.Set(id, position);
            world.Rotation.Set(id, new Rotation(uprightRotation));
            world.Scale.Set(id, new Scale { Value = Vector3.One });
            world.Velocity.Set(id, new Velocity { Linear = clampedVelocity });
            world.RigidBody.Set(id, new RigidBody
            {
                Type = BodyType.Kinematic,
                Shape = ColliderShape.Capsule,
                Size = PlayerCapsuleSize,
                Material = SurfaceMaterial.Stone,
                Layer = CollisionLayer.Player,
            });
            world.Renderable.Set(id, new Renderable
            {
                Mesh = BuiltInAssets.CapsuleMesh,
                Material = BuiltInAssets.PlayerMaterial,
            });
            world.Place(id);
            world.Players.Add(id);
            PrimaryEntity = id;
            TrySendOwnEntity(new NetEntId(serverId, id));
            return;
        }

        var previous = world.Position.Get(PrimaryEntity).Value;
        var teleport = Vector3.DistanceSquared(previous, position.Value) > MaxPushStep * MaxPushStep;
        world.Position.Set(PrimaryEntity, position);
        world.Rotation.Set(PrimaryEntity, new Rotation(uprightRotation));
        world.Velocity.Set(PrimaryEntity, new Velocity { Linear = teleport ? Vector3.Zero : clampedVelocity });
    }

    public void Hold(NetEntId entity, Vector3 at)
    {
        if (entity.Server == serverId) world.Grips.Hold(entity.Entity, at);
    }

    public void Release(NetEntId entity)
    {
        if (entity.Server == serverId) world.Grips.Release(entity.Entity);
    }

    public void Throw(NetEntId entity, Vector3 velocity)
    {
        if (entity.Server == serverId) world.Grips.Throw(entity.Entity, velocity);
    }

    private void TrySendOwnEntity(NetEntId entity)
    {
        try
        {
            World.OwnEntity(entity);
        }
        catch (RpcException e) when (e is RpcConnectionClosedException or RpcSystemNotAvailableException)
        {
            logger.LogDebug(e, "Could not send OwnEntity to {Client}", this);
        }
    }

    private static Vector3 ClampSpeed(Vector3 velocity)
    {
        if (!float.IsFinite(velocity.X) || !float.IsFinite(velocity.Y) || !float.IsFinite(velocity.Z))
            return Vector3.Zero;
        var sq = velocity.LengthSquared();
        return sq > MaxPlayerSpeed * MaxPlayerSpeed ? velocity * (MaxPlayerSpeed / MathF.Sqrt(sq)) : velocity;
    }

    private static Quaternion YawOnly(Quaternion q)
    {
        // Keep the player capsule upright while preserving horizontal facing direction.
        var yaw = MathF.Atan2(2f * (q.W * q.Y + q.X * q.Z), 1f - 2f * (q.Y * q.Y + q.Z * q.Z));
        return float.IsFinite(yaw) ? Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw) : Quaternion.Identity;
    }

    public void Ping(i64 clientTimestamp)
    {
        try
        {
            Latency.Pong(clientTimestamp);
        }
        catch (RpcException e) when (e is RpcConnectionClosedException or RpcSystemNotAvailableException)
        {
            logger.LogDebug(e, "Could not answer ping from {Client}", this);
        }
    }

    public override string ToString() => $"Player {Connection.RemoteEndPoint}";
}
