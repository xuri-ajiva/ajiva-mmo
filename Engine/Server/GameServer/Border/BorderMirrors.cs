using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Physics;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Interception;
using Engine.Server.Core.Rpc;

namespace Engine.Server.GameServer.Border;

/// <summary>
/// Copies of what neighbours have near the border, so things on both sides collide (P10), and the same for them. Part of
/// <see cref="BorderHandover"/>, which receives the messages and decides who owns what.
/// </summary>
/// <remarks>
/// <para>Each worker sends a neighbour what its bodies can touch: what is within <see cref="Margin"/> of its region or
/// gets there soon, and what lies against something of the neighbour's that reaches in farther than that, such as a
/// big box. All about an entity at first and when it changes, then only its motion, and only while it moves: resting
/// piles cost nothing. A mirror that is no longer needed goes after <see cref="Linger"/>.</para>
/// <para>Only looks a chunk deep: something centred farther from the border than that isn't mirrored, however big.</para>
/// <para>A mirror (<see cref="NServerEcs.Mirrors"/>) is a body with its real mass that is put where its owner has it
/// every tick (<see cref="PhysicsWorld.Follow"/>), and stands still while the owner's sleeps. When two crates hit across
/// a border, each side works out the hit for both and keeps its own crate's share. As immovable bodies instead,
/// every contact pushed twice as hard and heaps on a border were a third flatter.</para>
/// <para>Mirrors are in no chunk, so they are never sent to players, handed over or mirrored on.</para>
/// </remarks>
[ExcludeFromInterception]
internal sealed class BorderMirrors(NServerEcs world, IBorderPeers peers, Func<PhysicsWorld> physics,
    Func<Destructibles?> destructibles, ILogger logger)
{
    private const i32 MaxBatch = 512;

    /// <summary>
    /// In metres. More makes more mirrors than bodies on a crowded border; the neighbour's bodies push against what is
    /// this deep, and what is behind that shows in how it moves.
    /// </summary>
    private const f32 Margin = 1;

    /// <summary>How far ahead a body's motion counts, in seconds; its mirror must be there before it hits something.</summary>
    private const f32 Lookahead = 0.2f;

    /// <summary>Ticks a mirror stays after it was last needed, so one at the margin doesn't come and go.</summary>
    private const u64 Linger = 50;

    /// <summary>What a neighbour was sent about one entity.</summary>
    private sealed class Sent
    {
        public MirrorMotion Motion;
        public u32 Cuts;
        public u64 SeenAt;
        public u64 NeededAt;
    }

    private sealed class Peer
    {
        public i32 Connection;

        /// <summary>Changes up to this version are with the neighbour.</summary>
        public u32 Version;

        public readonly Dictionary<EntityId, Sent> Entities = [];
    }

    private readonly Dictionary<ServerId, Peer> _peers = [];
    private readonly Dictionary<NetEntId, EntityId> _mirrors = [];
    private readonly List<EntityId> _new = [], _moved = [], _gone = [];
    private readonly List<ServerId> _left = [];
    private readonly List<MirrorMotion> _motions = [];
    private readonly List<Aabb> _reaching = [];

    /// <summary>Copies of neighbours' entities here.</summary>
    public i32 Count => _mirrors.Count;

    // What this worker sends.

    /// <param name="offeredTo">The neighbour an entity is on offer to, which has a trial body or its own instead.</param>
    public void Send(u64 tick, Func<EntityId, ServerId> offeredTo)
    {
        var linked = peers.Linked;
        foreach (var (id, _) in _peers)
            if (!linked.Any(neighbour => neighbour.Id == id)) _left.Add(id);
        foreach (var id in _left) _peers.Remove(id);
        _left.Clear();
        if (linked.Count == 0) return;

        foreach (var neighbour in linked)
        {
            if (!_peers.TryGetValue(neighbour.Id, out var peer)) _peers[neighbour.Id] = peer = new Peer();
            if (peer.Connection != neighbour.Connection)
            {
                // It dropped every mirror with the old connection.
                peer.Entities.Clear();
                peer.Connection = neighbour.Connection;
            }

            Compare(tick, neighbour, peer, offeredTo);
            if (Send(tick, neighbour, peer)) continue;
            peer.Entities.Clear();
            peer.Connection = -1;
        }

        // What changes from here on has a newer version.
        var version = world.CloseVersion();
        foreach (var peer in _peers.Values) peer.Version = version;
    }

    /// <summary>Forgets that a neighbour has the entity: it drops the mirror when the entity is offered to it.</summary>
    public void Offered(ServerId to, EntityId entity)
    {
        if (_peers.TryGetValue(to, out var peer)) peer.Entities.Remove(entity);
    }

    /// <summary>Finds what is new, moved or gone for one neighbour.</summary>
    private void Compare(u64 tick, in BorderNeighbour neighbour, Peer peer, Func<EntityId, ServerId> offeredTo)
    {
        _new.Clear();
        _moved.Clear();
        _motions.Clear();
        _gone.Clear();
        var near = InMetres(neighbour.Area).Expanded(Margin);
        FindReaching(neighbour.Id, near);
        foreach (var (coord, chunk) in world.Grid.Chunks)
        {
            if (!IsNear(coord, neighbour.Area)) continue;
            foreach (var entity in chunk.Entities)
            {
                if (!Collides(entity) || offeredTo(entity) == neighbour.Id) continue;
                var known = peer.Entities.TryGetValue(entity, out var sent);
                var needed = IsNeeded(entity, near);
                if (!needed && (sent is null || tick - sent.NeededAt > Linger)) continue;
                var motion = MotionOf(entity);
                if (sent is null) peer.Entities[entity] = sent = new Sent();
                if (needed) sent.NeededAt = tick;
                sent.SeenAt = tick;
                if (known && !IsRedefined(entity, peer.Version))
                {
                    if (motion == sent.Motion) continue;
                    sent.Motion = motion;
                    _moved.Add(entity);
                    _motions.Add(motion);
                    continue;
                }

                sent.Motion = motion;
                _new.Add(entity);
            }
        }

        foreach (var (entity, sent) in peer.Entities)
        {
            if (sent.SeenAt == tick) continue;
            _gone.Add(entity);
            peer.Entities.Remove(entity); // allowed while enumerating
        }
    }

    /// <summary>
    /// The bodies that reach out of the neighbour's surroundings into this worker's region and are simulated over there,
    /// or will be in a moment: its own, and this worker's that are on their way to it. What they touch here it needs too.
    /// A small body on the border never reaches out, so one mirror doesn't bring the next through a whole pile.
    /// </summary>
    private void FindReaching(ServerId neighbour, in Aabb near)
    {
        _reaching.Clear();
        foreach (var (name, mirror) in _mirrors)
            if (name.Server == neighbour) Add(mirror, near);
        foreach (var stray in world.Strays)
            if (world.IsAlive(stray) && near.Overlaps(Aabb.Around(world.Position.Get(stray).Value, Vector3.Zero))) Add(stray, near);

        void Add(EntityId entity, in Aabb near)
        {
            if (world.Store<Destructible>().Has(entity)) return; // nothing pushes a house
            if (BoundsOf(entity) is not { } bounds || near.Contains(bounds)) return;
            _reaching.Add(bounds.Expanded(Margin));
        }
    }

    private bool IsNeeded(EntityId entity, in Aabb near)
    {
        if (BoundsOf(entity) is not { } bounds) return false; // it gets its body in this tick
        if (near.Overlaps(bounds)) return true;
        foreach (ref readonly var reaching in CollectionsMarshal.AsSpan(_reaching))
            if (reaching.Overlaps(bounds)) return true;
        return false;
    }

    /// <summary>Where the entity's body is and gets to soon, or null if it has none.</summary>
    private Aabb? BoundsOf(EntityId entity)
    {
        var id = world.PhysicsBody.TryGet(entity, out var link) ? link.Body :
            destructibles()?.States.TryGetValue(entity, out var structure) == true ? structure.Standing : default;
        if (!physics().IsValid(id)) return null;
        ref readonly var body = ref physics().Get(id);
        return body.Bounds.Swept(body.LinearVelocity * Lookahead);
    }

    private Aabb InMetres(in HyperAreaCoord area)
    {
        var size = world.Grid.GridInfo.ChunkSize;
        return new Aabb(new Vector3((f32)area.Min.X * size.X, (f32)area.Min.Y * size.Y, (f32)area.Min.Z * size.Z),
            new Vector3((f32)area.Max.X * size.X, (f32)area.Max.Y * size.Y, (f32)area.Max.Z * size.Z));
    }

    private bool Send(u64 tick, in BorderNeighbour neighbour, Peer peer)
    {
        try
        {
            foreach (var batch in _gone.Chunk(MaxBatch)) neighbour.Border.Unmirror(batch);
            foreach (var batch in _new.Chunk(MaxBatch))
            {
                var components = new List<u8>();
                EntityColumns.Write(components, world, batch, ComponentSync.Workers);
                neighbour.Border.Mirror(tick, batch, components.ToArray(), PiecesOf(batch, world, destructibles()));
                foreach (var entity in batch) SendStructure(neighbour.Border, entity, peer.Entities[entity]);
            }

            for (var start = 0; start < _moved.Count; start += MaxBatch)
            {
                var count = Math.Min(MaxBatch, _moved.Count - start);
                neighbour.Border.Move(tick, _moved.GetRange(start, count).ToArray(), _motions.GetRange(start, count).ToArray());
            }

            return true;
        }
        catch (RpcException e)
        {
            logger.LogDebug(e, "Could not send mirrors to {Server}", neighbour.Id);
            return false;
        }
    }

    /// <summary>The neighbour builds an uncut structure itself; a cut one it needs piece by piece.</summary>
    private void SendStructure(IBorder border, EntityId entity, Sent sent)
    {
        if (!world.Store<Destructible>().TryGet(entity, out var structure) || structure.Cuts <= sent.Cuts ||
            destructibles() is not { } known || !known.States.TryGetValue(entity, out var state)) return;
        border.MirrorStructure(entity, state.Cuts, known.Encode(entity));
        sent.Cuts = state.Cuts;
    }

    /// <summary>Of each entity its pieces if it is a loose part; empty if none is.</summary>
    public static u8[] PiecesOf(EntityId[] entities, NServerEcs world, Destructibles? destructibles) =>
        destructibles is not null && entities.Any(world.Store<LoosePart>().Has)
            ? StructureCodec.WriteGroups([.. entities.Select(entity => destructibles.PiecesOf(entity) ?? [])])
            : [];

    private bool Collides(EntityId entity) =>
        world.RigidBody.Has(entity) || world.Store<Destructible>().Has(entity);

    /// <summary>Whether something neighbours get changed, other than how it moves.</summary>
    private bool IsRedefined(EntityId entity, u32 since)
    {
        foreach (var store in world.Stores)
        {
            if (store.LastChanged <= since || (store.Type.Sync & ComponentSync.Workers) == 0) continue;
            if (store == world.Position || store == world.Rotation || store == world.Velocity) continue;
            if (store.ChangedSince(entity, since)) return true;
        }

        return false;
    }

    private MirrorMotion MotionOf(EntityId entity)
    {
        world.Velocity.TryGet(entity, out var velocity);
        return new MirrorMotion(BorderHandover.PoseOf(world, entity), velocity.Linear, velocity.Angular, velocity.Resting);
    }

    /// <summary>Within a chunk of the region, corners included.</summary>
    private static bool IsNear(ChunkCoord chunk, in HyperAreaCoord region)
    {
        var (min, max) = (region.Min, region.Max);
        return chunk.X >= min.X - 1 && chunk.X <= max.X && chunk.Y >= min.Y - 1 && chunk.Y <= max.Y &&
               chunk.Z >= min.Z - 1 && chunk.Z <= max.Z && chunk.Level >= min.Level && chunk.Level < max.Level;
    }

    // What neighbours send.

    /// <param name="isOurs">Whether this worker has an entity as a trial body or took it, so it needs no mirror.</param>
    public void OnMirror(MirrorMessage message, f32 late, Func<NetEntId, bool> isOurs)
    {
        var members = new EntityId[message.Entities.Length];
        var isNew = new bool[members.Length];
        for (var i = 0; i < members.Length; i++)
        {
            var name = new NetEntId(message.From, message.Entities[i]);
            if (isOurs(name)) continue;
            if (_mirrors.TryGetValue(name, out members[i])) continue;
            isNew[i] = true;
            _mirrors[name] = members[i] = world.CreateEntity();
            world.Mirrors.Add(members[i]);
        }

        List<ConvexHull[]> pieces = [];
        try
        {
            EntityColumns.Read(message.Components, world, members, ComponentSync.Workers);
            if (message.Pieces.Length > 0) pieces = StructureCodec.ReadGroups(message.Pieces);
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
        {
            logger.LogError(e, "Could not read {Count} mirrors from {Server}", members.Length, message.From);
            foreach (var entity in message.Entities) Drop(new NetEntId(message.From, entity));
            return;
        }

        for (var i = 0; i < members.Length; i++)
        {
            if (!world.IsAlive(members[i])) continue;
            if (isNew[i] && i < pieces.Count && pieces[i].Length > 0) destructibles()?.Adopt(members[i], pieces[i]);
            BorderHandover.MoveOn(world, members[i], late);
        }
    }

    public void OnMove(MoveMessage message, f32 late)
    {
        for (var i = 0; i < Math.Min(message.Entities.Length, message.Motions.Length); i++)
        {
            if (!_mirrors.TryGetValue(new NetEntId(message.From, message.Entities[i]), out var mirror)) continue;
            ref readonly var motion = ref message.Motions[i];
            world.Position.Edit(mirror).Value = motion.Pose.Position;
            if (world.Rotation.Has(mirror)) world.Rotation.Edit(mirror).Value = motion.Pose.Rotation;
            world.Velocity.Set(mirror, new Velocity
            {
                Linear = motion.Linear, Angular = motion.Angular, Resting = motion.Resting,
            });
            BorderHandover.MoveOn(world, mirror, late);
        }
    }

    public void OnStructure(StructureMessage message)
    {
        if (_mirrors.TryGetValue(new NetEntId(message.From, message.Entities[0]), out var mirror))
            destructibles()?.Restore(mirror, message.Cuts, message.State);
    }

    public void Drop(NetEntId name)
    {
        if (!_mirrors.Remove(name, out var mirror)) return;
        world.Mirrors.Remove(mirror);
        world.DeleteEntity(mirror);
    }

    /// <summary>The connection they came over is gone, or a new one starts from scratch.</summary>
    public void DropAll(ServerId from)
    {
        foreach (var (name, _) in _mirrors)
            if (name.Server == from) Drop(name); // allowed while enumerating
    }
}
