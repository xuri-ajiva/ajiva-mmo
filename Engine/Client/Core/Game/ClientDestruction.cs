using Engine.Client.Renderer.ClientCommon;
using System.Diagnostics;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Physics;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Interception;

namespace Engine.Client.Core.Game;

/// <summary>Pieces to draw: in their body's frame, placed by <see cref="Transform"/>.</summary>
/// <param name="Pieces">A new array whenever the group's pieces change, so it can key a mesh.</param>
/// <param name="Key">The same for the same body from one update to the next, for smoothing.</param>
public sealed record DestructionDraw(ConvexHull[] Pieces, RigidTransform Transform, bool Loose, EntityId Key);

/// <summary>
/// The client's copies of the destructibles it sees (P9): cuts them as the servers report
/// (<see cref="IWorldStream.StructureCut"/>), asks for the pieces when its copy is behind or came out different, and
/// gives loose parts their shapes. Publishes what to draw after every physics update.
/// </summary>
/// <remarks>Everything but <see cref="Draws"/> runs with <see cref="NClientEcsWorld.Sync"/> held.</remarks>
[ExcludeFromInterception]
public sealed class ClientDestruction(NClientEcsWorld world, ClientGameLogic logic, ILogger<ClientDestruction> logger)
{
    /// <summary>Asked again after this long without an answer.</summary>
    private static readonly TimeSpan RequestAgain = TimeSpan.FromSeconds(2);

    private readonly Dictionary<ServerId, IDestruction> _servers = [];
    private readonly Dictionary<EntityId, (u32 Cuts, i64 At)> _requested = [];
    private readonly List<EntityId> _shapeless = [];
    private Destructibles? _destructibles;
    private EcsPhysics? _physics;
    private DestructionDraw[] _draws = [];

    /// <summary>What to draw, as of the last physics update; read from any thread.</summary>
    public DestructionDraw[] Draws => Volatile.Read(ref _draws);

    /// <summary>When <see cref="Draws"/> was published, a <see cref="Stopwatch"/> timestamp.</summary>
    public i64 DrawsAt => Volatile.Read(ref _drawsAt);

    private i64 _drawsAt;

    /// <summary>Structures whose copy was cut, restored or asked for, for the editor.</summary>
    public (i32 Cut, i32 Restored, i32 Requested, i32 Mismatched) Counts => (_cutCount, _restoredCount, _requestCount, _mismatchCount);

    private i32 _cutCount, _restoredCount, _requestCount, _mismatchCount;

    /// <summary>Uses the client's physics: standing pieces go into its world, loose parts get their shapes.</summary>
    internal void Attach(EcsPhysics physics)
    {
        _physics = physics;
        _destructibles = new Destructibles(world, physics.Physics, logic.EntityFor);
        physics.Shapes = _destructibles;
    }

    /// <summary>Whether requests to <paramref name="server"/> have somewhere to go.</summary>
    public bool KnowsServer(ServerId server) => _servers.ContainsKey(server);

    /// <summary>The server's <see cref="IDestruction"/>, as the client's connection to it has it.</summary>
    public void LearnServer(ServerId server, IDestruction proxy) => _servers[server] = proxy;

    /// <summary>See <see cref="IWorldStream.StructureCut"/>.</summary>
    public void OnCut(NetEntId structure, u32 cut, in CutTool tool, ReadOnlySpan<i32> removed, i32 added, i32 loose)
    {
        if (_destructibles is null) return;
        var entity = logic.EntityFor(structure);
        _destructibles.Sync();
        if (!_destructibles.States.TryGetValue(entity, out var state)) return; // not seen yet: its chunk will tell

        if (state.Cuts > cut) return; // already has it, from a state sent after
        if (state.Cuts < cut)
        {
            Request(structure, entity, cut + 1);
            return;
        }

        var result = _destructibles.Cut(entity, tool);
        _cutCount++;
        if (!removed.SequenceEqual(result.Removed) || result.Added != added || result.Loose != loose)
        {
            _mismatchCount++;
            logger.LogInformation("Cut {Cut} of {Structure} came out different here ({Added} pieces, {Loose} loose; " +
                                  "the server got {ServerAdded}, {ServerLoose}); asking for its pieces", cut, structure,
                result.Added, result.Loose, added, loose);
            Request(structure, entity, cut + 1);
        }
    }

    /// <summary>See <see cref="IWorldStream.StructureState"/>.</summary>
    public void OnState(NetEntId structure, u32 cuts, ReadOnlySpan<u8> state)
    {
        if (_destructibles is null) return;
        var entity = logic.EntityFor(structure);
        _destructibles.Sync();
        if (!world.IsAlive(entity)) return;
        _destructibles.Restore(entity, cuts, state);
        _requested.Remove(entity);
        _restoredCount++;
    }

    /// <summary>See <see cref="IWorldStream.PartState"/>.</summary>
    public void OnPart(NetEntId part, ReadOnlySpan<u8> data)
    {
        if (_destructibles is null) return;
        var entity = logic.EntityFor(part);
        if (!world.IsAlive(entity) || StructureCodec.ReadGroups(data) is not [{ Length: > 0 } pieces]) return;
        _destructibles.Adopt(entity, pieces); // gets its body before the next step
        _requested.Remove(entity);
    }

    /// <summary>Before physics steps: new and gone structures, copies behind, loose parts that can get their shape now.</summary>
    internal void BeforeStep()
    {
        if (_destructibles is null || _physics is null) return;
        _destructibles.Sync();
        var store = world.Store<Destructible>();
        foreach (var (entity, state) in _destructibles.States)
        {
            var cuts = store.Get(entity).Cuts;
            if (cuts > state.Cuts && logic.GetNetworkId(entity) is { } name) Request(name, entity, cuts);
        }

        _shapeless.Clear();
        var bodies = world.Store<PhysicsBody>();
        var parts = world.Store<LoosePart>();
        foreach (var entity in world.Query(parts))
        {
            if (_destructibles.ShapeOf(entity) is null)
            {
                if (!_destructibles.HasStructureOf(parts.Get(entity)) && logic.GetNetworkId(entity) is { } name)
                    RequestPart(name, entity);
            }
            else if (!bodies.Has(entity)) _shapeless.Add(entity);
        }

        foreach (var entity in _shapeless) _physics.RebuildBody(entity);
    }

    /// <summary>After physics stepped: where everything is now.</summary>
    /// <param name="smoothing">What corrections moved, so parts glide there instead of jumping.</param>
    internal void AfterStep(PoseSmoothing smoothing)
    {
        if (_destructibles is null || _physics is null) return;
        var draws = new List<DestructionDraw>();
        foreach (var (entity, state) in _destructibles.States)
            if (state.StandingPieces.Length > 0)
                draws.Add(new DestructionDraw(state.StandingPieces, _destructibles.FrameOf(entity), false, entity));

        var bodies = world.Store<PhysicsBody>();
        var parts = world.Store<LoosePart>();
        foreach (var entity in world.Query(parts))
        {
            if (_destructibles.PiecesOf(entity) is not { } pieces) continue;
            var transform = bodies.TryGet(entity, out var link) && _physics.Physics.IsValid(link.Body)
                ? _physics.Physics.Get(link.Body).Transform
                : _destructibles.FrameOf(entity);
            draws.Add(new DestructionDraw(pieces, smoothing.Shown(entity, transform), true, entity));
        }

        if (draws.Count == 0 && _draws.Length == 0) return;
        Volatile.Write(ref _draws, [.. draws]);
        Volatile.Write(ref _drawsAt, Stopwatch.GetTimestamp());
    }

    private void Request(NetEntId structure, EntityId entity, u32 cuts) =>
        Request(structure, entity, cuts, server => server.RequestStructure(structure));

    private void RequestPart(NetEntId part, EntityId entity) =>
        Request(part, entity, 0, server => server.RequestPart(part));

    private void Request(NetEntId structure, EntityId entity, u32 cuts, Action<IDestruction> ask)
    {
        var now = Stopwatch.GetTimestamp();
        if (_requested.TryGetValue(entity, out var last) && last.Cuts >= cuts &&
            Stopwatch.GetElapsedTime(last.At, now) < RequestAgain) return;
        if (!_servers.TryGetValue(structure.Server, out var server)) return;
        try
        {
            ask(server);
            _requested[entity] = (cuts, now);
            _requestCount++;
        }
        catch (RpcException e)
        {
            logger.LogDebug(e, "Could not ask for the pieces of {Structure}", structure);
        }
    }
}
