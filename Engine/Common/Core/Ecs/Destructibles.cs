using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Physics;
using Engine.Common.Core.Rpc;
using Engine.Interception;

namespace Engine.Common.Core.Ecs;

/// <summary>One <see cref="Destructible"/>'s pieces, as this process has them.</summary>
public sealed class DestructibleState(Structure structure)
{
    public Structure Structure { get; internal set; } = structure;

    /// <summary>The static body of what stands; none once nothing does.</summary>
    public BodyId Standing { get; internal set; }

    /// <summary>The pieces of <see cref="Standing"/>; a new array whenever they change, so it can key a mesh.</summary>
    public ConvexHull[] StandingPieces { get; internal set; } = [];

    /// <summary>
    /// Every group that came loose, by <see cref="LoosePart.Group"/>, centred on its mass (see <see cref="LooseCenters"/>);
    /// null where this process missed one.
    /// </summary>
    public List<ConvexHull[]?> LooseGroups { get; } = [];

    /// <summary>
    /// Where each loose group's body starts, in the structure's frame: its mass centre, which is its pieces' origin.
    /// Zero for groups this copy got from <see cref="Destructibles.Restore"/>, which only authorities' spawns need.
    /// </summary>
    public List<Vector3> LooseCenters { get; } = [];

    /// <summary>The cuts this copy has had; <see cref="Destructible.Cuts"/> is the authority's.</summary>
    public u32 Cuts { get; internal set; }

    internal readonly List<CompoundShape?> LooseShapes = [];
}

/// <summary>What one cut did to a structure, as <see cref="IWorldStream.StructureCut"/> reports it.</summary>
/// <param name="FirstGroup">The group number of the first part that came loose.</param>
public readonly record struct DestructibleCut(i32[] Removed, i32 Added, i32 FirstGroup, i32 Loose)
{
    public bool Changed => Removed.Length > 0;
}

/// <summary>
/// The <see cref="Destructible"/> entities of a world and their pieces (P8, P9), the same on servers and clients: each
/// is a static compound body in the physics world, cut with tools given in its own frame, and the groups that come
/// loose give the shapes of <see cref="LoosePart"/> bodies (<see cref="IBodyShapes"/>).
/// </summary>
/// <remarks>Not thread-safe: use it where the world and its physics are used, under the world's lock.</remarks>
[ExcludeFromInterception]
public sealed class Destructibles : IBodyShapes
{
    /// <summary>A beam's half length is its direction's length; a plane's slab reaches this far.</summary>
    private const f32 BeamSides = 16;

    private readonly EcsWorld _world;
    private readonly PhysicsWorld _physics;
    private readonly Func<NetEntId, EntityId> _resolve;
    private readonly ComponentStore<Destructible> _destructible;
    private readonly ComponentStore<LoosePart> _loose;
    private readonly ComponentStore<Position> _position;
    private readonly ComponentStore<Rotation> _rotation;
    private readonly Dictionary<EntityId, DestructibleState> _states = [];
    private readonly List<EntityId> _gone = [];

    /// <summary>Loose parts whose structure this process may not have.</summary>
    private readonly Dictionary<EntityId, (ConvexHull[] Pieces, CompoundShape Shape)> _adopted = [];

    /// <param name="resolve">This process's entity for a structure's <see cref="NetEntId"/>, or Invalid.</param>
    public Destructibles(EcsWorld world, PhysicsWorld physics, Func<NetEntId, EntityId> resolve)
    {
        _world = world;
        _physics = physics;
        _resolve = resolve;
        _destructible = world.Store<Destructible>();
        _loose = world.Store<LoosePart>();
        _position = world.Store<Position>();
        _rotation = world.Store<Rotation>();
    }

    public IReadOnlyDictionary<EntityId, DestructibleState> States => _states;

    /// <summary>The pieces a <see cref="DestructibleShape"/> starts with.</summary>
    public static Structure Build(in Destructible destructible) => destructible.Shape switch
    {
        DestructibleShape.BlockHouse => new Structure(
            StructureBuilders.BlockHouse(Math.Max((i32)destructible.Width, 2), Math.Max((i32)destructible.Depth, 2),
                Math.Max((i32)destructible.Rows, 1))),
        _ => throw new ArgumentOutOfRangeException(nameof(destructible), destructible.Shape, null),
    };

    /// <summary>
    /// Builds new destructibles and forgets deleted ones. Cheap when nothing changed; call it before using the states.
    /// </summary>
    public void Sync()
    {
        foreach (var entity in _world.Query(_destructible))
            if (!_states.ContainsKey(entity)) Create(entity);

        _gone.Clear();
        foreach (var (entity, state) in _states)
            if (!_world.IsAlive(entity) || !_destructible.Has(entity)) _gone.Add(entity);
        foreach (var entity in _gone)
        {
            DestroyStanding(_states[entity]);
            _states.Remove(entity);
        }

        _gone.Clear();
        foreach (var part in _adopted.Keys)
            if (!_world.IsAlive(part)) _gone.Add(part);
        foreach (var part in _gone) _adopted.Remove(part);
    }

    /// <summary>
    /// Gives a <see cref="LoosePart"/> its pieces, so it no longer depends on its structure being here: it came from
    /// another server, or this client never saw the structure.
    /// </summary>
    public void Adopt(EntityId part, ConvexHull[] pieces) =>
        _adopted[part] = (pieces, Compound(pieces));

    /// <summary>Whether this process has the structure a part came from.</summary>
    public bool HasStructureOf(in LoosePart part) => _states.ContainsKey(_resolve(part.Structure));

    /// <summary>Cuts a structure with a tool in its own frame.</summary>
    public DestructibleCut Cut(EntityId entity, in CutTool tool)
    {
        if (!_states.TryGetValue(entity, out var state)) return new DestructibleCut([], 0, 0, 0);
        var cut = tool.Kind switch
        {
            CutToolKind.Plane => state.Structure.Slice(CutPlane.Through(tool.Origin, tool.Direction)),
            CutToolKind.Beam => CutBeam(state.Structure, tool),
            _ => throw new ArgumentOutOfRangeException(nameof(tool), tool.Kind, null),
        };

        if (cut.Removed.Count == 0) return new DestructibleCut([], 0, state.LooseGroups.Count, 0); // missed: no cut

        state.Cuts++;
        var firstGroup = state.LooseGroups.Count;
        foreach (var group in cut.Loose)
        {
            state.LooseGroups.Add(Structure.Centered([.. group.Select(i => state.Structure.Pieces[i]!.Hull)],
                out var center));
            state.LooseCenters.Add(center);
            state.LooseShapes.Add(null);
            state.Structure.Detach(group);
        }

        RebuildStanding(entity, state);
        return new DestructibleCut([.. cut.Removed], cut.Added.Count, firstGroup, cut.Loose.Count);
    }

    /// <summary>A tool in world space, moved into the structure's frame.</summary>
    public CutTool ToLocal(EntityId entity, in CutTool world)
    {
        var frame = FrameOf(entity).Inverse;
        return world with { Origin = frame.Apply(world.Origin), Direction = frame.Rotate(world.Direction) };
    }

    /// <summary>The structure's pieces and loose groups, for <see cref="IWorldStream.StructureState"/>.</summary>
    public byte[] Encode(EntityId entity)
    {
        var state = _states[entity];
        var groups = state.LooseGroups.Select(g => g ?? []).ToList();
        return StructureCodec.Write(state.Structure, groups);
    }

    /// <summary>Replaces this copy of a structure with the authority's.</summary>
    public void Restore(EntityId entity, u32 cuts, ReadOnlySpan<u8> data)
    {
        if (!_states.TryGetValue(entity, out var state))
        {
            if (!_destructible.Has(entity)) return;
            Create(entity);
            state = _states[entity];
        }

        var (structure, groups) = StructureCodec.Read(data);
        state.Structure = structure;
        state.Cuts = cuts;
        state.LooseGroups.Clear();
        state.LooseCenters.Clear();
        state.LooseShapes.Clear();
        foreach (var group in groups)
        {
            state.LooseGroups.Add(group.Length == 0 ? null : group);
            state.LooseCenters.Add(Vector3.Zero);
            state.LooseShapes.Add(null);
        }

        RebuildStanding(entity, state);
    }

    /// <summary>The compound of a <see cref="LoosePart"/>'s pieces, once its structure's copy has them.</summary>
    public Shape? ShapeOf(EntityId entity)
    {
        if (_adopted.TryGetValue(entity, out var adopted)) return adopted.Shape;
        if (!_loose.TryGet(entity, out var part)) return null;
        var structure = _resolve(part.Structure);
        if (!_states.TryGetValue(structure, out var state) || part.Group >= state.LooseGroups.Count) return null;
        if (state.LooseGroups[part.Group] is not { } pieces) return null;
        return state.LooseShapes[part.Group] ??= Compound(pieces);
    }

    private static CompoundShape Compound(ConvexHull[] pieces) =>
        new([.. pieces.Select(p => new CompoundChild(p, RigidTransform.Identity))]);

    /// <summary>The pieces of a loose part, in its body's frame, once known.</summary>
    public ConvexHull[]? PiecesOf(EntityId entity)
    {
        if (_adopted.TryGetValue(entity, out var adopted)) return adopted.Pieces;
        if (!_loose.TryGet(entity, out var part)) return null;
        var structure = _resolve(part.Structure);
        return _states.TryGetValue(structure, out var state) && part.Group < state.LooseGroups.Count
            ? state.LooseGroups[part.Group]
            : null;
    }

    public RigidTransform FrameOf(EntityId entity) => new(_position.Get(entity).Value,
        _rotation.TryGet(entity, out var rotation) ? rotation.Value : Quaternion.Identity);

    private void Create(EntityId entity)
    {
        var state = new DestructibleState(Build(_destructible.Get(entity)));
        _states[entity] = state;
        RebuildStanding(entity, state);
    }

    private void RebuildStanding(EntityId entity, DestructibleState state)
    {
        DestroyStanding(state);
        var pieces = state.Structure.Pieces.Where(p => p is not null).Select(p => p!.Hull).ToArray();
        state.StandingPieces = pieces;
        if (pieces.Length == 0) return;
        var frame = FrameOf(entity);
        state.Standing = _physics.CreateBody(new BodyDesc(
            Compound(pieces))
        {
            Type = BodyType.Static,
            Position = frame.Position,
            Rotation = frame.Rotation,
            Material = SurfaceMaterials.Get(_destructible.Get(entity).Material),
        });
    }

    private void DestroyStanding(DestructibleState state)
    {
        if (_physics.IsValid(state.Standing)) _physics.DestroyBody(state.Standing); // wakes what rested on it
        state.Standing = BodyId.None;
    }

    /// <summary>A cylinder centred on the origin, along the direction, as long as twice the direction.</summary>
    private static StructureCut CutBeam(Structure structure, in CutTool tool)
    {
        var length = tool.Direction.Length();
        var axis = tool.Direction / length;
        var beam = HullCutter.Cylinder(tool.Radius, length, (i32)BeamSides);
        var placed = new RigidTransform(tool.Origin, FromYTo(axis));
        return structure.Cut(HullCutter.PlanesOf(beam, placed), beam.ComputeBounds(placed));
    }

    /// <summary>The rotation that turns +Y onto <paramref name="direction"/> (unit length).</summary>
    private static Quaternion FromYTo(Vector3 direction)
    {
        var dot = Vector3.Dot(Vector3.UnitY, direction);
        if (dot > 0.9999f) return Quaternion.Identity;
        if (dot < -0.9999f) return Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
        var axis = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, direction));
        return Quaternion.CreateFromAxisAngle(axis, MathF.Acos(dot));
    }
}
