using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Physics;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.Systems;
using Engine.Server.Core;
using Engine.Server.GameServer;

namespace Engine.Server.GameServer.Systems;

/// <summary>
/// This worker's destructibles (P9): builds and cuts them, turns the groups that come loose into entities, and tells
/// every player that sees a structure what a cut did (<see cref="IWorldStream.StructureCut"/>), before the chunk
/// updates that add the loose parts. Players that missed cuts ask for the pieces (<see cref="IDestruction"/>).
/// </summary>
/// <remarks>Everything here runs under the world lock: the tick, and the handlers, which dispatch in the tick.</remarks>
public sealed class StructureSystem(NServerEcs world, GameServerInstanceConfig config, ILogger<StructureSystem> logger)
    : IServerSystem
{
    private Destructibles _destructibles = null!;
    private NetworkSystem _network = null!;
    private u64 _tick;

    public Destructibles Destructibles => _destructibles;

    public Task InitializeAsync(ISystemManager manager, CancellationToken token = default)
    {
        var physics = manager.GetSystem<PhysicsSystem>()!;
        _network = manager.GetSystem<NetworkSystem>()!;
        _destructibles = new Destructibles(world, physics.Physics,
            id => id.Server == config.Id ? id.Entity : EntityId.Invalid);
        physics.Shapes = _destructibles;
        return Task.CompletedTask;
    }

    public void Tick(UpdateInfo info)
    {
        _tick = info.Ticks;
        world.DoLocked(_destructibles.Sync);
    }

    /// <summary>A block house standing at <paramref name="at"/>; see <see cref="IDestruction.Build"/>.</summary>
    public EntityId Build(Vector3 at, f32 yaw, u8 width, u8 depth, u8 rows)
    {
        var entity = world.CreateEntity(world.GroupAt(at));
        world.Position.Set(entity, new Position(at));
        world.Rotation.Set(entity, new Rotation(Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw)));
        world.Scale.Set(entity, new Scale { Value = Vector3.One });
        world.Store<Destructible>().Set(entity, new Destructible
        {
            Shape = DestructibleShape.BlockHouse,
            Width = width,
            Depth = depth,
            Rows = rows,
            Material = SurfaceMaterial.Stone,
        });
        world.Place(entity);
        _destructibles.Sync();
        logger.LogInformation("Built a {Width}x{Depth}x{Rows} house at {Position}: {Entity}", width, depth, rows, at, entity);
        return entity;
    }

    /// <summary>Cuts every structure a world-space tool reaches; see <see cref="IDestruction.Cut"/>.</summary>
    /// <returns>How many structures it cut.</returns>
    public i32 Cut(in CutTool tool)
    {
        _destructibles.Sync();
        var cut = 0;
        foreach (var entity in _destructibles.States.Keys.ToArray())
        {
            if (world.Mirrors.Contains(entity)) continue; // its owner cuts it, and sends what is left
            var local = _destructibles.ToLocal(entity, tool);
            var before = _destructibles.States[entity].Cuts;
            var result = _destructibles.Cut(entity, local);
            if (!result.Changed) continue;
            cut++;

            ref var component = ref world.Store<Destructible>().Edit(entity);
            component.Cuts = _destructibles.States[entity].Cuts;
            var name = new NetEntId(config.Id, entity);
            for (var group = result.FirstGroup; group < result.FirstGroup + result.Loose; group++)
                SpawnLoose(entity, name, (u16)group);
            Broadcast(entity, name, before, local, result);
            logger.LogInformation("Cut {Structure}: {Removed} pieces into {Added}, {Loose} parts came loose", entity,
                result.Removed.Length, result.Added, result.Loose);
        }

        return cut;
    }

    /// <summary>Sends a structure's pieces to one player; see <see cref="IDestruction.RequestStructure"/>.</summary>
    public void SendState(NetEntId structure, IWorldStream to)
    {
        _destructibles.Sync();
        if (structure.Server != config.Id || !_destructibles.States.TryGetValue(structure.Entity, out var state)) return;
        to.StructureState(_tick, structure, state.Cuts, _destructibles.Encode(structure.Entity));
    }

    /// <summary>Sends a loose part's pieces to one player; see <see cref="IDestruction.RequestPart"/>.</summary>
    public void SendPart(NetEntId part, IWorldStream to)
    {
        if (part.Server == config.Id && world.IsAlive(part.Entity) && _destructibles.PiecesOf(part.Entity) is { } pieces)
            to.PartState(_tick, part, StructureCodec.WriteGroups([pieces]));
    }

    /// <summary>Whether <paramref name="at"/> is in this worker's region.</summary>
    public bool Owns(Vector3 at)
    {
        world.ChunkFor(new Position(at), out var outside);
        return !outside;
    }

    /// <summary>A loose part starts at its pieces' mass centre, which is the origin of their frame.</summary>
    private void SpawnLoose(EntityId structure, NetEntId name, u16 group)
    {
        var frame = _destructibles.FrameOf(structure);
        var at = frame.Apply(_destructibles.States[structure].LooseCenters[group]);
        var entity = world.CreateEntity(world.GroupAt(at));
        world.Position.Set(entity, new Position(at) { Level = world.Position.Get(structure).Level });
        world.Rotation.Set(entity, new Rotation(frame.Rotation));
        world.Scale.Set(entity, new Scale { Value = Vector3.One });
        world.Velocity.Set(entity, new Velocity());
        world.RigidBody.Set(entity, new RigidBody
        {
            Type = BodyType.Dynamic,
            Shape = ColliderShape.Pieces,
            Material = world.Store<Destructible>().Get(structure).Material,
        });
        world.Store<LoosePart>().Set(entity, new LoosePart { Structure = name, Group = group });
        world.Place(entity);
    }

    /// <summary>To every player that has the structure's chunk; others get its cut count with the chunk and ask.</summary>
    private void Broadcast(EntityId structure, NetEntId name, u32 before, in CutTool local, in DestructibleCut result)
    {
        var chunk = world.Spacial.Get(structure).CurrentChunk;
        foreach (var player in _network._connectionContexts.Values)
        {
            if (!player.View.Seen.ContainsKey(chunk)) continue;
            try
            {
                player.World.StructureCut(_tick, name, before, local, result.Removed, result.Added, result.Loose);
            }
            catch (RpcException e)
            {
                logger.LogDebug(e, "Could not send a cut of {Structure} to {Player}", structure, player);
            }
        }
    }
}

/// <summary>A connection's <see cref="IDestruction"/>; dispatched in the tick, under the world lock.</summary>
internal sealed class DestructionHandler(IWorldStream client, StructureSystem structures) : IDestruction
{
    public void RequestStructure(NetEntId structure) => structures.SendState(structure, client);

    public void RequestPart(NetEntId part) => structures.SendPart(part, client);

    public void Build(Vector3 at, f32 yaw, u8 width, u8 depth, u8 rows)
    {
        if (!structures.Owns(at)) return;
        structures.Build(at, yaw, Math.Clamp(width, (u8)2, (u8)32), Math.Clamp(depth, (u8)2, (u8)32),
            Math.Clamp(rows, (u8)1, (u8)12));
    }

    public void Cut(CutTool tool)
    {
        if (!f32.IsFinite(tool.Radius) || tool.Direction.LengthSquared() is 0 or > 1e6f) return;
        structures.Cut(tool);
    }
}
