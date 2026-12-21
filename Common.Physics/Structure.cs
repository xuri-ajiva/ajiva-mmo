using System.Numerics;

namespace Common.Physics;

/// <summary>One convex piece of a <see cref="Structure"/>, in the structure's frame.</summary>
/// <param name="Anchored">Held by something outside the structure: the ground, a foundation, a support the level names.</param>
/// <param name="Cuts">How many cuts made this piece; a piece cut too often turns into debris instead (no slivers).</param>
public sealed record StructurePiece(ConvexHull Hull, bool Anchored, i32 Cuts = 0)
{
    public Aabb Bounds { get; } = Hull.ComputeBounds(RigidTransform.Identity);
}

/// <summary>What a cut did to a <see cref="Structure"/>.</summary>
/// <param name="Removed">Pieces taken out or replaced by the cut, by their index before it.</param>
/// <param name="Added">Indices of the pieces the cut made.</param>
/// <param name="Debris">Pieces too small or cut too often to keep, which the caller may turn into debris.</param>
/// <param name="Loose">Groups of piece indices that no longer reach an anchor: each comes loose as one body.</param>
public sealed record StructureCut(
    IReadOnlyList<i32> Removed, IReadOnlyList<i32> Added, IReadOnlyList<ConvexHull> Debris, IReadOnlyList<i32[]> Loose);

/// <summary>
/// A destructible object as convex pieces with bonds where they touch (P8a). Cuts subtract a convex tool from the
/// pieces it reaches; afterwards the groups of pieces that no longer reach an anchored piece come loose.
/// </summary>
/// <remarks>
/// <para>A plane cut is a thin slab (<see cref="Kerf"/>): the two sides then don't touch, so they aren't bonded across
/// the cut, while the pieces left around a hole share faces and stay bonded to each other.</para>
/// <para>Pieces are bonded where they share a face, not just an edge or corner, so blocks set corner to corner don't
/// hold each other up.</para>
/// <para>Indices stay valid: cut or detached pieces leave a null behind, new ones go to the end.</para>
/// </remarks>
public sealed class Structure
{
    /// <summary>Pieces closer than this (m) are bonded.</summary>
    public const f32 BondDistance = 0.002f;

    /// <summary>Pieces share a face, and so are bonded, where their contact spans at least this much (m²).</summary>
    public const f32 MinBondArea = 0.0004f;

    /// <summary>A plane cut takes out a slab this thick (m).</summary>
    public const f32 Kerf = 0.02f;

    /// <summary>Pieces smaller than this (m³) become debris instead of pieces.</summary>
    public const f32 MinPieceVolume = 0.001f;

    /// <summary>A piece made by this many cuts becomes debris when cut again.</summary>
    public const i32 MaxCuts = 6;

    private readonly List<StructurePiece?> _pieces = [];
    private readonly List<HashSet<i32>> _bonds = [];
    private readonly Narrowphase _narrowphase = new();

    public Structure(IEnumerable<StructurePiece> pieces)
    {
        foreach (var piece in pieces) Add(piece);
        for (var i = 0; i < _pieces.Count; i++) BondWithOthers(i);
    }

    /// <summary>A structure with its pieces at these indices, gaps included, as <see cref="Pieces"/> lists them.</summary>
    public static Structure FromSlots(IEnumerable<StructurePiece?> slots)
    {
        var structure = new Structure([]);
        foreach (var piece in slots)
        {
            structure._pieces.Add(piece);
            structure._bonds.Add([]);
        }

        for (var i = 0; i < structure._pieces.Count; i++)
            if (structure._pieces[i] is not null) structure.BondWithOthers(i);
        return structure;
    }

    /// <summary>The pieces by index; null where one was cut or came loose.</summary>
    public IReadOnlyList<StructurePiece?> Pieces => _pieces;

    public i32 Count => _pieces.Count(p => p is not null);

    public IReadOnlySet<i32> BondsOf(i32 piece) => _bonds[piece];

    /// <summary>Cuts the tool bounded by <paramref name="toolPlanes"/> (outward, in the structure's frame) out of every piece it reaches.</summary>
    public StructureCut Cut(ReadOnlySpan<CutPlane> toolPlanes, Aabb toolBounds)
    {
        var removed = new List<i32>();
        var added = new List<i32>();
        var debris = new List<ConvexHull>();
        for (var i = 0; i < _pieces.Count; i++)
        {
            if (_pieces[i] is not { } piece || !piece.Bounds.Overlaps(toolBounds)) continue;
            var parts = HullCutter.Subtract(piece.Hull, toolPlanes, out var taken);
            if (taken is null) continue; // missed

            removed.Add(i);
            Remove(i);
            foreach (var part in parts)
            {
                if (piece.Cuts + 1 > MaxCuts || part.ComputeMass(1).Mass < MinPieceVolume) debris.Add(part);
                else added.Add(Add(new StructurePiece(part, piece.Anchored && TouchesAnchor(part, piece), piece.Cuts + 1)));
            }
        }

        foreach (var index in added) BondWithOthers(index);
        return new StructureCut(removed, added, debris, LooseGroups());
    }

    /// <summary>A plane cut: a slab <see cref="Kerf"/> thick around the plane, as far as the structure reaches.</summary>
    public StructureCut Slice(CutPlane plane)
    {
        var half = Kerf / 2;
        var span = Bounds();
        var reach = (span.Max - span.Min).Length() + 1;
        var u = Geometry.Perpendicular(plane.Normal);
        var w = Vector3.Cross(plane.Normal, u);
        var center = plane.Normal * plane.Offset;
        // A slab: the two faces of the plane, then four far sides.
        CutPlane[] planes =
        [
            new(plane.Normal, plane.Offset + half), new(-plane.Normal, -plane.Offset + half),
            CutPlane.Through(center + u * reach, u), CutPlane.Through(center - u * reach, -u),
            CutPlane.Through(center + w * reach, w), CutPlane.Through(center - w * reach, -w),
        ];
        return Cut(planes, span);
    }

    /// <summary>Takes pieces out of the structure, such as a group that came loose; their bonds go with them.</summary>
    public void Detach(IEnumerable<i32> pieces)
    {
        foreach (var index in pieces) Remove(index);
    }

    /// <summary>Bounds of all pieces, in the structure's frame.</summary>
    public Aabb Bounds()
    {
        var min = new Vector3(f32.MaxValue);
        var max = new Vector3(f32.MinValue);
        foreach (var piece in _pieces)
        {
            if (piece is null) continue;
            min = Vector3.Min(min, piece.Bounds.Min);
            max = Vector3.Max(max, piece.Bounds.Max);
        }

        return new Aabb(min, max);
    }

    /// <summary>
    /// Groups of pieces with no path of bonds to an anchored piece. Each group is connected, so it moves as one body.
    /// </summary>
    public List<i32[]> LooseGroups()
    {
        var held = new bool[_pieces.Count];
        var queue = new Queue<i32>();
        for (var i = 0; i < _pieces.Count; i++)
        {
            if (_pieces[i] is not { Anchored: true }) continue;
            held[i] = true;
            queue.Enqueue(i);
        }

        Spread(queue, held);

        var groups = new List<i32[]>();
        for (var i = 0; i < _pieces.Count; i++)
        {
            if (_pieces[i] is null || held[i]) continue;
            var group = new List<i32> { i };
            held[i] = true;
            queue.Enqueue(i);
            while (queue.TryDequeue(out var piece))
            foreach (var other in _bonds[piece])
            {
                if (held[other]) continue;
                held[other] = true;
                group.Add(other);
                queue.Enqueue(other);
            }

            groups.Add([.. group]);
        }

        return groups;
    }

    private void Spread(Queue<i32> queue, bool[] reached)
    {
        while (queue.TryDequeue(out var piece))
        foreach (var other in _bonds[piece])
        {
            if (reached[other]) continue;
            reached[other] = true;
            queue.Enqueue(other);
        }
    }

    private i32 Add(StructurePiece piece)
    {
        _pieces.Add(piece);
        _bonds.Add([]);
        return _pieces.Count - 1;
    }

    private void Remove(i32 index)
    {
        foreach (var other in _bonds[index]) _bonds[other].Remove(index);
        _bonds[index].Clear();
        _pieces[index] = null;
    }

    private void BondWithOthers(i32 index)
    {
        var piece = _pieces[index]!;
        var near = piece.Bounds.Expanded(BondDistance);
        for (var j = 0; j < _pieces.Count; j++)
        {
            if (j == index || _pieces[j] is not { } other || _bonds[index].Contains(j) || !near.Overlaps(other.Bounds)) continue;
            _narrowphase.Collide(piece.Hull, RigidTransform.Identity, other.Hull, RigidTransform.Identity, BondDistance,
                out var manifold);
            if (SpannedArea(manifold) < MinBondArea) continue; // an edge or a corner, not a shared face
            _bonds[index].Add(j);
            _bonds[j].Add(index);
        }
    }

    /// <summary>The largest triangle between contact points: about zero along a shared edge or corner.</summary>
    private static f32 SpannedArea(in Manifold manifold)
    {
        f32 largest = 0;
        for (var i = 0; i < manifold.Count; i++)
        for (var j = i + 1; j < manifold.Count; j++)
        for (var k = j + 1; k < manifold.Count; k++)
        {
            var a = manifold.Points[i].PointB;
            var area = Vector3.Cross(manifold.Points[j].PointB - a, manifold.Points[k].PointB - a).Length() / 2;
            largest = MathF.Max(largest, area);
        }

        return largest;
    }

    /// <summary>
    /// Whether a part of an anchored piece still holds the anchor: it reaches as low as the piece did. An anchor is
    /// where a piece stands, so the part that kept the piece's bottom keeps it.
    /// </summary>
    private static bool TouchesAnchor(ConvexHull part, StructurePiece piece) =>
        part.ComputeBounds(RigidTransform.Identity).Min.Y <= piece.Bounds.Min.Y + BondDistance;
}
