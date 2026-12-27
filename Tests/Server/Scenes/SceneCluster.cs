using System.Diagnostics.Metrics;
using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using Engine.Common.Core.SpacialPartitioning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Engine.Server.GameServer.Border;
using Engine.Server.Core;
using Engine.Server.Core.Rpc;
using Engine.Server.Core.SpacialPartitioning;
using Engine.Server.GameServer;
using Engine.Server.GameServer.Systems;
using Engine.Server.GameServer.Visibility;

namespace Tests.Server.Scenes;

/// <summary>A worker's world, physics and chunk stream to one player, without the network.</summary>
internal sealed class SceneWorker
{
    public readonly i32 Index;
    public readonly HyperAreaCoord Area;
    public readonly NServerEcs World;
    public readonly PhysicsSystem Physics;
    public readonly ServerMetrics Metrics;

    /// <summary>Its links to other workers, once a <see cref="SceneBorders"/> connects them.</summary>
    public BorderHandover? Handover;

    public ServerId Id => new((u16)(Index + 1));

    public readonly Destructibles Destructibles;
    public readonly ChunkVisibility Visibility = new();
    public readonly ChunkViewer Viewer = new(); // a player at the origin, which sees the whole scene

    public SceneWorker(i32 index, HyperAreaCoord area, SpacialGridInfo grid, LevelColliderSet level)
    {
        Index = index;
        Area = area;
        var metrics = new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>();
        World = new NServerEcs(Metrics = new ServerMetrics(metrics));
        World.Reset(grid, area);
        Physics = new PhysicsSystem(World, new GameServerInstanceConfig
        {
            GridInfo = grid,
            InitialRegion = new RegionAssignment(new ServerId((u16)(index + 1)), area, 0),
        }, NullLogger<PhysicsSystem>.Instance);
        Physics.UseLevel(level);
        Destructibles = new Destructibles(World, Physics.Physics, id => id.Server == Id ? id.Entity : EntityId.Invalid);
        Physics.Shapes = Destructibles;
    }

    public bool Owns(ChunkCoord chunk) =>
        chunk.X >= Area.Min.X && chunk.X < Area.Max.X && chunk.Y >= Area.Min.Y && chunk.Y < Area.Max.Y &&
        chunk.Z >= Area.Min.Z && chunk.Z < Area.Max.Z;

    /// <summary>The components the rotating-box prefab spawns with.</summary>
    public EntityId SpawnRotatingBox(Vector3 at)
    {
        var id = SpawnBox(at, new Vector3(0.5f), BodyType.Dynamic);
        World.Velocity.Set(id, new Velocity { Angular = Vector3.UnitZ });
        return id;
    }

    public EntityId SpawnBox(Vector3 at, Vector3 halfExtents, BodyType type)
    {
        var id = World.CreateEntity(World.GroupAt(at));
        World.Position.Set(id, new Position(at));
        World.Rotation.Set(id, new Rotation(Quaternion.Identity));
        World.Scale.Set(id, new Scale { Value = Vector3.One });
        World.Velocity.Set(id, new Velocity());
        World.RigidBody.Set(id, new RigidBody
        {
            Type = type, Shape = ColliderShape.Box, Size = halfExtents,
            Material = SurfaceMaterial.Wood,
        });
        World.Place(id);
        return id;
    }
}

/// <summary>
/// Connects workers for handovers, with <paramref name="delay"/> ticks from one to another (0: a call arrives in the
/// same tick at workers that come later in the list, else in the next).
/// </summary>
internal sealed class SceneBorders
{
    private readonly SceneWorker[] _workers;
    private readonly SpacialGridInfo _grid;
    private readonly SceneClient? _client;
    private readonly u64 _delay;
    private readonly List<(u64 Due, Action Deliver)>[] _underway;
    private u64 _now;

    /// <summary>Sent between workers for mirrors.</summary>
    public i64 MirrorBytes;

    /// <summary>As if there were no connections for mirrors, only for handovers.</summary>
    public bool WithoutMirrors { get; set; }

    /// <summary>Raise it for new connections between all.</summary>
    public i32 Connection = 1;

    /// <summary>Calls from one worker to another that are lost, as when their connection drops.</summary>
    public Func<ServerId, ServerId, bool> Lost = (_, _) => false;

    public SceneBorders(SceneWorker[] workers, SpacialGridInfo grid, SceneClient? client, u64 delay = 0)
    {
        (_workers, _grid, _client, _delay) = (workers, grid, client, delay);
        _underway = [.. workers.Select(_ => new List<(u64, Action)>())];
        foreach (var worker in workers)
            worker.Handover = new BorderHandover(worker.World, worker.Id, new Peers(this, worker),
                () => worker.Physics.Physics, () => worker.Destructibles, worker.Metrics,
                NullLogger.Instance);
    }

    /// <summary>Opens a new connection between all.</summary>
    public void Reopen()
    {
        foreach (var link in _links.Values) link.Reopen();
    }

    public void Close(ServerId from, ServerId to) => _links[(from, to)].Close();

    private readonly Dictionary<(ServerId From, ServerId To), Link> _links = [];

    /// <summary>One worker's tick up to its physics: handovers, then its grid and what it sends the client.</summary>
    /// <param name="now">
    /// What delays are counted in, if not <paramref name="tick"/>: a worker that is too slow falls behind in its ticks.
    /// </param>
    public void Tick(SceneWorker worker, u64 tick, f32 deltaTime, u64? now = null)
    {
        _now = now ?? tick;
        var underway = _underway[worker.Index];
        foreach (var (_, deliver) in underway.Where(call => call.Due <= _now)) deliver();
        underway.RemoveAll(call => call.Due <= _now);
        worker.Handover!.Tick(tick, deltaTime);
        var version = worker.World.UpdateGrid();
        _client?.Receive(worker, version);
    }

    private sealed class Peers(SceneBorders borders, SceneWorker me) : IBorderPeers
    {
        public ServerId OwnerOf(ChunkCoord chunk) =>
            borders._workers.FirstOrDefault(worker => worker.Owns(chunk))?.Id ?? ServerId.Invalid;

        public bool Exists(ServerId server) => true;

        public IBorder LinkTo(ServerId server)
        {
            if (!borders._links.TryGetValue((me.Id, server), out var link))
                borders._links[(me.Id, server)] = link = new Link(borders, me.Id, borders._workers[server.Value - 1]);
            return link;
        }

        public IReadOnlyList<BorderNeighbour> Linked => borders.WithoutMirrors
            ? []
            : [.. borders._workers.Where(worker => worker != me).Select(worker => new BorderNeighbour(worker.Id, worker.Area,
                LinkTo(worker.Id), borders.Connection))];

        public void Transferred(u64 tick, IReadOnlyList<Transfer> transfers) => borders._client?.Transferred(transfers);
    }

    private sealed class Link : IBorder
    {
        private readonly SceneBorders _borders;
        private readonly ServerId _from;
        private readonly SceneWorker _to;
        private BorderInbox _inbox = null!;

        public Link(SceneBorders borders, ServerId from, SceneWorker to)
        {
            (_borders, _from, _to) = (borders, from, to);
            Reopen();
        }

        public void Reopen()
        {
            var old = _inbox;
            _inbox = new BorderInbox(_to.Handover!);
            _inbox.Open(_from);
            old?.Dispose();
        }

        public void Close() => _inbox.Dispose();

        public void Open(ServerId sender) => throw new NotSupportedException();

        public void Mirror(u64 tick, ReadOnlySpan<EntityId> entities, ReadOnlySpan<u8> components, ReadOnlySpan<u8> pieces)
        {
            var (e, c, p) = (entities.ToArray(), components.ToArray(), pieces.ToArray());
            _borders.MirrorBytes += e.Length * 8 + c.Length + p.Length;
            Later(() => _inbox.Mirror(tick, e, c, p));
        }

        public void MirrorStructure(EntityId entity, u32 cuts, ReadOnlySpan<u8> state)
        {
            var s = state.ToArray();
            _borders.MirrorBytes += s.Length;
            Later(() => _inbox.MirrorStructure(entity, cuts, s));
        }

        public void Move(u64 tick, ReadOnlySpan<EntityId> entities, ReadOnlySpan<MirrorMotion> motions)
        {
            var (e, m) = (entities.ToArray(), motions.ToArray());
            _borders.MirrorBytes += e.Length * 64;
            Later(() => _inbox.Move(tick, e, m));
        }

        public void Unmirror(ReadOnlySpan<EntityId> entities)
        {
            var e = entities.ToArray();
            Later(() => _inbox.Unmirror(e));
        }

        public void Offer(u64 tick, bool insist, ReadOnlySpan<EntityId> entities, ReadOnlySpan<u8> components,
            ReadOnlySpan<u8> pieces)
        {
            var (e, c, p) = (entities.ToArray(), components.ToArray(), pieces.ToArray());
            Later(() => _inbox.Offer(tick, insist, e, c, p));
        }

        public void Check(u64 tick, ReadOnlySpan<EntityId> entities, ReadOnlySpan<HandoverPose> poses)
        {
            var (e, p) = (entities.ToArray(), poses.ToArray());
            Later(() => _inbox.Check(tick, e, p));
        }

        public void Took(ReadOnlySpan<EntityId> entities, ReadOnlySpan<EntityId> newIds)
        {
            var (e, n) = (entities.ToArray(), newIds.ToArray());
            Later(() => _inbox.Took(e, n));
        }

        public void Refused(ReadOnlySpan<EntityId> entities, ReadOnlySpan<HandoverRefusal> reasons)
        {
            var (e, r) = (entities.ToArray(), reasons.ToArray());
            Later(() => _inbox.Refused(e, r));
        }

        private void Later(Action deliver)
        {
            if (_borders.Lost(_from, _to.Id)) return;
            _borders._underway[_to.Index].Add((_borders._now + _borders._delay, deliver));
        }
    }
}

/// <summary>
/// Takes chunk streams from several workers into one grid, as ClientGameLogic does: a chunk is one member list
/// whoever sends it, a full load replaces it, and components are read for the members in order. Each worker plans
/// its deliveries with <see cref="ChunkVisibility"/> as ChunkSystem does.
/// </summary>
internal sealed class SceneClient
{
    public readonly EcsWorld World = new(EcsSide.Client);

    /// <summary>The client runs the same physics on what it has, as the game client does.</summary>
    public readonly EcsPhysics Physics;

    /// <param name="simulationRadius">Around the focus; bodies farther out are only extrapolated (P6). 0 simulates all.</param>
    public SceneClient(SpacialGridInfo grid, LevelColliderSet level, Vector3 focus = default, f32 simulationRadius = 0)
    {
        _grid = grid;
        Physics = new EcsPhysics(World, World.DeletedBodies, NullLogger.Instance)
        {
            HoldBodiesAtRest = true, Focus = focus, SimulationRadius = simulationRadius, Corrections = Corrections,
        };
        Physics.SetStaticWorld(level.Colliders, level.Volumes, level.Matrix);
    }

    /// <summary>What corrections moved; the scene clears it.</summary>
    public readonly List<PoseCorrection> Corrections = [];

    private readonly SpacialGridInfo _grid;
    public readonly Dictionary<(i32 Server, EntityId Entity), EntityId> Ids = [];
    public i32 Unreadable;

    /// <summary>Component bytes received since the last report.</summary>
    public i64 Bytes;

    private readonly Dictionary<ChunkCoord, List<EntityId>> _chunks = [];
    private readonly ChunkUpdate _update = new();

    public bool Visible(EntityId local)
    {
        foreach (var members in _chunks.Values)
            if (members.Contains(local)) return true;
        return false;
    }

    /// <summary>Every entity some chunk has, and how many are in more than one.</summary>
    public HashSet<EntityId> AllVisible(out i32 twice)
    {
        var all = new HashSet<EntityId>();
        twice = 0;
        foreach (var members in _chunks.Values)
        foreach (var member in members)
            if (!all.Add(member)) twice++;
        return all;
    }

    /// <summary>The new names stand for the entities it has; the old ones still find them.</summary>
    public void Transferred(IReadOnlyList<Transfer> transfers)
    {
        foreach (var (_, from, to) in transfers)
            if (Ids.TryGetValue((from.Server.Value - 1, from.Entity), out var local))
                Ids.TryAdd((to.Server.Value - 1, to.Entity), local);
    }

    /// <summary>Takes in what the worker sends now, at once.</summary>
    public void Receive(SceneWorker worker, u32 version)
    {
        foreach (var deliver in Send(worker, version)) deliver();
    }

    /// <summary>What the worker sends now, as calls that take it in: keep them a while for a network delay.</summary>
    public List<Action> Send(SceneWorker worker, u32 version)
    {
        var deliveries = new List<Action>();
        var (server, world) = (worker.Index, worker.World);
        Func<EntityId, ChunkCoord> chunkOf = id => world.Spacial.Get(id).CurrentChunk;
        worker.Visibility.Plan(world.Grid, [worker.Viewer], version, worker.Area);
        foreach (var index in worker.Viewer.Deliveries)
        {
            var (coord, chunk, seen, _) = worker.Visibility.Deliveries[index];
            _update.Build(world, _grid, coord, chunk, seen, chunkOf);
            EntityId[] left = [.. _update.Removed, .. _update.Moved], added = [.. _update.Added];
            var components = _update.Components.ToArray();
            deliveries.Add(() => Take(server, coord, seen == ChunkUpdate.NothingSeen, left, added, components));
        }

        return deliveries;
    }

    private void Take(i32 server, ChunkCoord coord, bool whole, EntityId[] left, EntityId[] added, u8[] components)
    {
        if (!_chunks.TryGetValue(coord, out var members)) _chunks[coord] = members = [];
        if (whole) members.Clear();
        foreach (var entity in left)
            if (Ids.TryGetValue((server, entity), out var local)) members.Remove(local);
        foreach (var entity in added)
        {
            if (!Ids.TryGetValue((server, entity), out var local))
                Ids[(server, entity)] = local = World.CreateEntity();
            members.Add(local);
        }

        Bytes += components.Length;
        try
        {
            EntityColumns.Read(components, World, CollectionsMarshal.AsSpan(members), ComponentSync.Clients,
                WireFrame.ForChunk(coord, _grid));
        }
        catch (InvalidDataException)
        {
            Unreadable++; // the game client logs these and drops the update
        }
    }
}
