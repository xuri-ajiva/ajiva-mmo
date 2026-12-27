using System.Numerics;

namespace Engine.Common.Physics;

/// <summary>One convex piece of a <see cref="Structure"/>, in the structure's frame.</summary>
/// <param name="Anchored">Held by something outside the structure: the ground, a foundation, a support the level names.</param>
/// <param name="Cuts">How many cuts made this piece; a piece cut too often turns into debris instead (no slivers).</param>
public sealed record StructurePiece(ConvexHull Hull, bool Anchored, i32 Cuts = 0)
{
    public Aabb Bounds { get; } = Hull.ComputeBounds(RigidTransform.Identity);

    /// <summary>
    /// How much the piece rested on when the structure was built (m² of contact below it; an anchored piece's own
    /// footprint), shared out by volume when it is cut. NaN until the structure works it out.
    /// </summary>
    public f32 Support { get; init; } = f32.NaN;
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
/// pieces it reaches; then pieces that lost too much of what they rest on break loose (P8b), and the groups of pieces
/// that no longer reach an anchored piece come loose.
/// </summary>
/// <remarks>
/// <para>A plane cut is a thin slab (<see cref="Kerf"/>): the two sides then don't touch, so they aren't bonded across
/// the cut, while the pieces left around a hole share faces and stay bonded to each other.</para>
/// <para>Pieces are bonded where they share a face, not just an edge or corner, so blocks set corner to corner don't
/// hold each other up.</para>
/// <para>Support ratio (P8b), instead of letting weight flow to the anchors: each piece remembers how much it rested
/// on when built (<see cref="StructurePiece.Support"/>). After a cut, a piece that still reaches an anchor but rests on
/// less than <see cref="SupportShare"/> of that breaks all its bonds and falls; that repeats until nothing more gives.
/// Groups that came loose as a whole aren't checked: they move as one body, so the top a slice cuts off slides away
/// whole.</para>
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

    /// <summary>A piece resting on less than this share of its <see cref="StructurePiece.Support"/> falls (P8b).</summary>
    public const f32 SupportShare = 0.4f;

    /// <summary>A contact counts as resting on something when its normal is within about 60° of vertical.</summary>
    private const f32 Upright = 0.5f;

    private readonly List<StructurePiece?> _pieces = [];
    private readonly List<HashSet<i32>> _bonds = [];

    /// <summary>For each piece, the pieces it rests on and how much contact each gives.</summary>
    private readonly List<Dictionary<i32, f32>> _restsOn = [];
    private readonly Narrowphase _narrowphase = new();

    public Structure(IEnumerable<StructurePiece> pieces)
    {
        foreach (var piece in pieces) Add(piece);
        for (var i = 0; i < _pieces.Count; i++) BondWithOthers(i);
        RecordSupport();
    }

    /// <summary>A structure with its pieces at these indices, gaps included, as <see cref="Pieces"/> lists them.</summary>
    public static Structure FromSlots(IEnumerable<StructurePiece?> slots)
    {
        var structure = new Structure([]);
        foreach (var piece in slots)
        {
            structure._pieces.Add(piece);
            structure._bonds.Add([]);
            structure._restsOn.Add([]);
        }

        for (var i = 0; i < structure._pieces.Count; i++)
            if (structure._pieces[i] is not null) structure.BondWithOthers(i);
        structure.RecordSupport(); // only fills in pieces that came without
        return structure;
    }

    /// <summary>The pieces by index; null where one was cut or came loose.</summary>
    public IReadOnlyList<StructurePiece?> Pieces => _pieces;

    public i32 Count => _pieces.Count(p => p is not null);

    public IReadOnlySet<i32> BondsOf(i32 piece) => _bonds[piece];

    /// <summary>How much a piece rests on now (m²), from the pieces under it; an anchored piece's own footprint.</summary>
    public f32 SupportOf(i32 piece) =>
        _pieces[piece] is { Anchored: true } anchored ? Footprint(anchored.Hull) : _restsOn[piece].Values.Sum();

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
            var volume = piece.Hull.ComputeMass(1).Mass;
            var support = piece.Anchored ? Footprint(piece.Hull) : piece.Support;
            foreach (var part in parts)
            {
                var partVolume = part.ComputeMass(1).Mass;
                if (piece.Cuts + 1 > MaxCuts || partVolume < MinPieceVolume) debris.Add(part);
                else
                {
                    var anchored = piece.Anchored && TouchesAnchor(part, piece);
                    added.Add(Add(new StructurePiece(part, anchored, piece.Cuts + 1)
                    {
                        // An anchored part rests on its footprint; the others on their share of what the piece rested on.
                        Support = anchored ? f32.NaN : support * partVolume / volume,
                    }));
                }
            }
        }

        foreach (var index in added) BondWithOthers(index);
        if (removed.Count > 0) Collapse();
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

    /// <summary>
    /// Pieces moved so their mass centre is the origin, for a body of their own: a body whose origin is far from its
    /// mass (the structure's base under a roof block) leads, smooths and side-tests about the wrong point.
    /// </summary>
    /// <param name="center">Where the mass centre was, in the pieces' old frame: the body goes there.</param>
    public static ConvexHull[] Centered(IReadOnlyList<ConvexHull> hulls, out Vector3 center)
    {
        var mass = 0f;
        var sum = Vector3.Zero;
        foreach (var hull in hulls)
        {
            var properties = hull.ComputeMass(1);
            mass += properties.Mass;
            sum += properties.Center * properties.Mass;
        }

        center = mass > 0 ? sum / mass : Vector3.Zero;
        var shift = new RigidTransform(-center, Quaternion.Identity);
        var result = new ConvexHull[hulls.Count];
        for (var i = 0; i < result.Length; i++) result[i] = hulls[i].Transformed(shift);
        return result;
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

    /// <summary>
    /// Breaks the bonds of every piece that still reaches an anchor but rests on less than <see cref="SupportShare"/>
    /// of its support, until none is left; those come loose one by one.
    /// </summary>
    private void Collapse()
    {
        var queue = new Queue<i32>();
        for (var fell = true; fell;)
        {
            fell = false;
            var held = new bool[_pieces.Count];
            for (var i = 0; i < _pieces.Count; i++)
            {
                if (_pieces[i] is not { Anchored: true }) continue;
                held[i] = true;
                queue.Enqueue(i);
            }

            Spread(queue, held);
            for (var i = 0; i < _pieces.Count; i++)
            {
                if (!held[i] || _pieces[i] is not { Anchored: false } piece || !(piece.Support > 0)) continue;
                if (SupportOf(i) >= SupportShare * piece.Support) continue;
                Unbond(i);
                fell = true;
            }
        }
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
        _restsOn.Add([]);
        return _pieces.Count - 1;
    }

    private void Remove(i32 index)
    {
        Unbond(index);
        _pieces[index] = null;
    }

    private void Unbond(i32 index)
    {
        foreach (var other in _bonds[index])
        {
            _bonds[other].Remove(index);
            _restsOn[other].Remove(index);
        }

        _bonds[index].Clear();
        _restsOn[index].Clear();
    }

    /// <summary>Sets <see cref="StructurePiece.Support"/> on the pieces that have none yet, from what they rest on now.</summary>
    private void RecordSupport()
    {
        for (var i = 0; i < _pieces.Count; i++)
            if (_pieces[i] is { } piece && f32.IsNaN(piece.Support) && !piece.Anchored)
                _pieces[i] = piece with { Support = SupportOf(i) };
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
            var area = ContactArea(manifold);
            if (area < MinBondArea) continue; // an edge or a corner, not a shared face
            _bonds[index].Add(j);
            _bonds[j].Add(index);

            // Resting on: the contact faces up or down, and the lower piece holds the upper.
            if (MathF.Abs(manifold.Normal.Y) < Upright) continue;
            if (piece.Bounds.Center.Y > other.Bounds.Center.Y) _restsOn[index][j] = area;
            else _restsOn[j][index] = area;
        }
    }

    /// <summary>The area of the polygon the contact points span: about zero along a shared edge or corner.</summary>
    private static f32 ContactArea(in Manifold manifold)
    {
        if (manifold.Count < 3) return 0;
        Span<Vector3> points = stackalloc Vector3[manifold.Count];
        var center = Vector3.Zero;
        for (var i = 0; i < points.Length; i++) center += points[i] = manifold.Points[i].PointB;
        center /= points.Length;

        // Around the normal, in order, then the fan of triangles from the centre.
        var normal = manifold.Normal;
        var u = Geometry.Perpendicular(normal);
        var w = Vector3.Cross(normal, u);
        Span<f32> angles = stackalloc f32[points.Length];
        for (var i = 0; i < points.Length; i++)
            angles[i] = MathF.Atan2(Vector3.Dot(points[i] - center, w), Vector3.Dot(points[i] - center, u));
        angles.Sort(points);
        f32 area = 0;
        for (var i = 0; i < points.Length; i++)
            area += Vector3.Cross(points[i] - center, points[(i + 1) % points.Length] - center).Length() / 2;
        return area;
    }

    /// <summary>The area of the faces a hull stands on: those facing down.</summary>
    private static f32 Footprint(ConvexHull hull)
    {
        f32 area = 0;
        for (var f = 0; f < hull.FaceCount; f++)
        {
            if (hull.FaceNormal(f).Y > -0.9f) continue;
            var loop = hull.FaceIndices(f);
            var first = hull.VertexList[loop[0]];
            for (var i = 1; i + 1 < loop.Length; i++)
                area += Vector3.Cross(hull.VertexList[loop[i]] - first, hull.VertexList[loop[i + 1]] - first).Length() / 2;
        }

        return area;
    }

    /// <summary>
    /// Whether a part of an anchored piece still holds the anchor: it reaches as low as the piece did. An anchor is
    /// where a piece stands, so the part that kept the piece's bottom keeps it.
    /// </summary>
    private static bool TouchesAnchor(ConvexHull part, StructurePiece piece) =>
        part.ComputeBounds(RigidTransform.Identity).Min.Y <= piece.Bounds.Min.Y + BondDistance;
}
