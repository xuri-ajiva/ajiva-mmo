using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Engine.Common.Physics;

internal struct ManifoldPoint
{
    /// <summary>On the surface of body A, world space.</summary>
    public Vector3 PointA;

    /// <summary>On the surface of body B, world space.</summary>
    public Vector3 PointB;

    /// <summary>Distance along the normal from A's surface to B's; negative while they overlap.</summary>
    public f32 Separation;
}

[InlineArray(Manifold.MaxPoints)]
internal struct ManifoldPoints
{
    private ManifoldPoint _element;
}

/// <summary>
/// One of the manifolds between two shapes. <see cref="Feature"/> tells apart the several a pair can have: the lowest
/// triangle of a mesh contact, the children of compounds; 0 for two convex shapes.
/// </summary>
internal struct ShapeContact
{
    public i32 Feature;
    public i32 BodyIndex;
    public Manifold Manifold;
}

/// <summary>Up to four contact points between two shapes, sharing one normal that points from A to B.</summary>
internal struct Manifold
{
    public const i32 MaxPoints = 4;

    public Vector3 Normal;
    public i32 Count;
    public ManifoldPoints Points;

    public void Add(Vector3 pointA, Vector3 pointB, f32 separation)
    {
        if (Count == MaxPoints) return;
        Points[Count++] = new ManifoldPoint { PointA = pointA, PointB = pointB, Separation = separation };
    }

    public void Flip()
    {
        Normal = -Normal;
        for (var i = 0; i < Count; i++)
        {
            ref var point = ref Points[i];
            (point.PointA, point.PointB) = (point.PointB, point.PointA);
        }
    }

    public readonly f32 MinSeparation
    {
        get
        {
            var min = f32.MaxValue;
            for (var i = 0; i < Count; i++) min = MathF.Min(min, Points[i].Separation);
            return min;
        }
    }
}

/// <summary>
/// Contact points between two shapes, made up to <c>margin</c> before they touch (speculative contacts). Separating
/// axis tests for hulls, closest points for spheres and capsules. Holds scratch buffers, so one per thread.
/// </summary>
/// <remarks>
/// While shapes are apart, a separating axis gives a distance that can be a little short near corners, so a body may
/// stop a hair early there. That is invisible; exact distances would need GJK, which can come with triangle meshes.
/// </remarks>
internal sealed class Narrowphase
{
    private const i32 MaxClipPoints = 64;

    /// <summary>An edge axis must beat the best face axis by this much to be used; faces give stabler manifolds.</summary>
    private const f32 EdgeTolerance = 0.005f;

    /// <summary>How far behind a mesh triangle its prism reaches.</summary>
    private const f32 PrismDepth = 0.25f;

    /// <summary>
    /// A mesh triangle's own face is used unless another axis separates by this much more. Without it, a box sliding
    /// from one triangle onto the next catches on the seam, whose side axis briefly separates best.
    /// </summary>
    private const f32 MeshFaceTolerance = 0.05f;

    /// <summary>A contact normal this close to a triangle's own is a face contact.</summary>
    private const f32 FaceNormal = 0.999f;

    /// <summary>How close to an active edge, in the triangle's plane, a contact point keeps a sideways normal.</summary>
    private const f32 ActiveEdgeDistance = 0.02f;

    /// <summary>Contacts that share a normal this closely, against different triangles, become one manifold.</summary>
    private const f32 SameNormal = 0.995f;

    /// <summary>
    /// A convex shape keeps at most this many contacts with one mesh, the deepest first, in directions that differ by
    /// more than <see cref="AlikeNormal"/>. A block against a dense mesh (cloth, an ornament) otherwise gets dozens that
    /// contradict each other, and the solver's impulses between them grow until it is thrown away. What is left out and
    /// still overlaps is among the deepest a step later.
    /// </summary>
    private const i32 MaxMeshContacts = 4;

    /// <summary>About 25°.</summary>
    private const f32 AlikeNormal = 0.9f;

    private readonly ConvexHull _prism = ConvexHull.Prism();
    private readonly List<i32> _triangles = [];

    private Vector3[] _verticesA = new Vector3[16];
    private Vector3[] _verticesB = new Vector3[16];
    private Plane[] _planesA = new Plane[16];
    private Plane[] _planesB = new Plane[16];
    private readonly Vector3[] _clipIn = new Vector3[MaxClipPoints];
    private readonly Vector3[] _clipOut = new Vector3[MaxClipPoints];

    private readonly record struct Plane(Vector3 Normal, f32 Offset)
    {
        public f32 Distance(Vector3 p) => Vector3.Dot(Normal, p) - Offset;
    }

    public void Collide(Shape a, in RigidTransform ta, Shape b, in RigidTransform tb, f32 margin, out Manifold manifold)
    {
        manifold = default;
        if (a.Kind > b.Kind)
        {
            Collide(b, tb, a, ta, margin, out manifold);
            manifold.Flip();
            return;
        }

        switch (a, b)
        {
            case (SphereShape sa, SphereShape sb):
                Spheres(ta.Position, sa.Radius, tb.Position, sb.Radius, margin, ref manifold);
                break;
            case (SphereShape sa, CapsuleShape cb):
            {
                var center = ta.Position;
                var closest = Geometry.ClosestOnSegment(center, tb.Apply(cb.LocalBottom), tb.Apply(cb.LocalTop));
                Spheres(center, sa.Radius, closest, cb.Radius, margin, ref manifold);
                break;
            }
            case (SphereShape sa, ConvexHull hb):
                SphereHull(ta.Position, sa.Radius, hb, tb, margin, ref manifold);
                break;
            case (CapsuleShape ca, CapsuleShape cb):
                Capsules(ca, ta, cb, tb, margin, ref manifold);
                break;
            case (CapsuleShape ca, ConvexHull hb):
                CapsuleHull(ca, ta, hb, tb, margin, ref manifold);
                break;
            case (ConvexHull ha, ConvexHull hb):
                Hulls(ha, ta, hb, tb, margin, ref manifold);
                break;
            default:
                throw new UnreachableException($"No collision for {a.Kind} and {b.Kind}; meshes go through CollideMesh.");
        }
    }

    /// <summary>
    /// Appends every contact between two shapes of any kind to <paramref name="output"/>, normals from
    /// <paramref name="a"/> to <paramref name="b"/>: one for two convex shapes, one per touching child of a compound,
    /// and per group of mesh triangles.
    /// </summary>
    public void CollideAll(Shape a, in RigidTransform ta, Shape b, in RigidTransform tb, f32 margin, List<ShapeContact> output)
    {
        if (a.Kind > b.Kind)
        {
            var first = output.Count;
            CollideAll(b, tb, a, ta, margin, output);
            for (var i = first; i < output.Count; i++)
            {
                var contact = output[i];
                contact.Manifold.Flip();
                output[i] = contact;
            }

            return;
        }

        if (a is CompoundShape compound)
        {
            // Each child against b; b is a compound or a mesh too, or the kinds would be the other way round.
            var bBounds = b.ComputeBounds(tb);
            for (var i = 0; i < compound.Children.Length; i++)
            {
                var child = compound.Children[i];
                var placed = ta.Child(child.Transform);
                if (!child.Shape.ComputeBounds(placed).Expanded(margin).Overlaps(bBounds)) continue;
                var first = output.Count;
                CollideAll(child.Shape, placed, b, tb, margin, output);
                for (var k = first; k < output.Count; k++)
                {
                    var contact = output[k];
                    contact.Feature = Combine(i, contact.Feature);
                    output[k] = contact;
                }
            }

            return;
        }

        switch (b)
        {
            case TriangleMeshShape mesh:
                CollideMesh(a, ta, mesh, tb, margin, output);
                return;
            case CompoundShape compoundB:
            {
                var aBounds = a.ComputeBounds(ta).Expanded(margin);
                for (var j = 0; j < compoundB.Children.Length; j++)
                {
                    var child = compoundB.Children[j];
                    var placed = tb.Child(child.Transform);
                    if (!child.Shape.ComputeBounds(placed).Overlaps(aBounds)) continue;
                    Collide(a, ta, child.Shape, placed, margin, out var manifold);
                    if (manifold.Count > 0) output.Add(new ShapeContact { Feature = j, Manifold = manifold });
                }

                return;
            }
            default:
            {
                Collide(a, ta, b, tb, margin, out var manifold);
                if (manifold.Count > 0) output.Add(new ShapeContact { Feature = 0, Manifold = manifold });
                return;
            }
        }
    }

    /// <summary>A child's index mixed into the feature of its contact; a clash only costs warm starting.</summary>
    private static i32 Combine(i32 child, i32 feature) => (child + 1) * 0x01000193 ^ feature;

    /// <summary>
    /// Appends contacts between a convex shape and the triangles of <paramref name="mesh"/> near it to
    /// <paramref name="output"/>, normals pointing from the convex shape to the mesh. Each triangle collides as a prism
    /// behind it, facing the convex shape's centre; contacts on triangles sharing a normal are merged.
    /// </summary>
    public void CollideMesh(Shape convex, in RigidTransform tc, TriangleMeshShape mesh, in RigidTransform tm, f32 margin,
        List<ShapeContact> output)
    {
        // In the mesh's frame; only the merged manifolds go back to the world.
        var local = new RigidTransform(tm.ApplyInverse(tc.Position), Quaternion.Conjugate(tm.Rotation) * tc.Rotation);
        _triangles.Clear();
        mesh.Query(convex.ComputeBounds(local).Expanded(margin), _triangles);
        if (_triangles.Count == 0) return;

        var first = output.Count;
        // Which side of a triangle the shape is on is decided by a point inside it: a hull's own centre, not its body's
        // origin, which for pieces placed in a structure's frame can lie metres away, past the floor.
        var center = local.Apply(convex is ConvexHull hull ? hull.Centroid : Vector3.Zero);
        foreach (var t in _triangles)
        {
            mesh.GetTriangle(t, out var a, out var b, out var c, out var normal);
            if (Vector3.Dot(normal, center - a) < 0) normal = -normal;
            if (Vector3.Dot(normal, Vector3.Cross(b - a, c - a)) > 0) _prism.SetPrism(a, b, c, normal, PrismDepth);
            else _prism.SetPrism(a, c, b, normal, PrismDepth);

            Collide(convex, local, _prism, RigidTransform.Identity, margin, out var manifold);
            if (manifold.Count == 0) continue;
            if (Vector3.Dot(manifold.Normal, -normal) < FaceNormal && !OnActiveEdge(manifold, a, b, c, normal, mesh.ActiveEdges(t)))
            {
                ToFaceNormal(ref manifold, a, normal, margin);
                if (manifold.Count == 0) continue;
            }

            Merge(output, first, mesh.SourceIndex(t), manifold);
        }

        KeepDeepest(output, first);
        for (var i = first; i < output.Count; i++)
        {
            var contact = output[i];
            ref var m = ref contact.Manifold;
            m.Normal = tm.Rotate(m.Normal);
            for (var p = 0; p < m.Count; p++)
            {
                ref var point = ref m.Points[p];
                point.PointA = tm.Apply(point.PointA);
                point.PointB = tm.Apply(point.PointB);
            }

            output[i] = contact;
        }
    }

    /// <summary>Leaves the deepest contacts from <paramref name="first"/> on; see <see cref="MaxMeshContacts"/>.</summary>
    private static void KeepDeepest(List<ShapeContact> output, i32 first)
    {
        var kept = first;
        while (kept < output.Count && kept - first < MaxMeshContacts)
        {
            var deepest = kept;
            for (var i = kept + 1; i < output.Count; i++)
                if (output[i].Manifold.MinSeparation < output[deepest].Manifold.MinSeparation) deepest = i;
            var contact = output[deepest];
            output[deepest] = output[kept];
            output[kept++] = contact;
            for (var i = output.Count - 1; i >= kept; i--)
                if (Vector3.Dot(output[i].Manifold.Normal, contact.Manifold.Normal) > AlikeNormal) output.RemoveAt(i);
        }

        output.RemoveRange(kept, output.Count - kept);
    }

    /// <summary>Whether a contact point lies, seen along the normal, on one of the triangle's active edges.</summary>
    private static bool OnActiveEdge(in Manifold manifold, Vector3 a, Vector3 b, Vector3 c, Vector3 normal, u8 activeEdges)
    {
        if (activeEdges == 0) return false;
        for (var i = 0; i < manifold.Count; i++)
        {
            var p = manifold.Points[i].PointB;
            p -= normal * Vector3.Dot(normal, p - a);
            if ((activeEdges & 1) != 0 && Vector3.DistanceSquared(p, Geometry.ClosestOnSegment(p, a, b)) < ActiveEdgeDistance * ActiveEdgeDistance) return true;
            if ((activeEdges & 2) != 0 && Vector3.DistanceSquared(p, Geometry.ClosestOnSegment(p, b, c)) < ActiveEdgeDistance * ActiveEdgeDistance) return true;
            if ((activeEdges & 4) != 0 && Vector3.DistanceSquared(p, Geometry.ClosestOnSegment(p, c, a)) < ActiveEdgeDistance * ActiveEdgeDistance) return true;
        }

        return false;
    }

    /// <summary>Turns a contact into one along the triangle's normal: each point on the convex shape against the plane.</summary>
    private static void ToFaceNormal(ref Manifold manifold, Vector3 a, Vector3 normal, f32 margin)
    {
        var face = new Manifold { Normal = -normal };
        for (var i = 0; i < manifold.Count; i++)
        {
            var onConvex = manifold.Points[i].PointA;
            var separation = Vector3.Dot(normal, onConvex - a);
            if (separation <= margin) face.Add(onConvex, onConvex - normal * separation, separation);
        }

        manifold = face;
    }

    private static void Merge(List<ShapeContact> output, i32 first, i32 feature, in Manifold manifold)
    {
        for (var i = first; i < output.Count; i++)
        {
            var existing = output[i];
            if (Vector3.Dot(existing.Manifold.Normal, manifold.Normal) < SameNormal) continue;

            Span<ManifoldPoint> points = stackalloc ManifoldPoint[2 * Manifold.MaxPoints];
            var count = 0;
            for (var p = 0; p < existing.Manifold.Count; p++) points[count++] = existing.Manifold.Points[p];
            for (var p = 0; p < manifold.Count; p++) points[count++] = manifold.Points[p];
            var merged = new Manifold { Normal = existing.Manifold.Normal };
            ReduceTo4(points[..count], merged.Normal, ref merged);
            output[i] = new ShapeContact { Feature = Math.Min(existing.Feature, feature), Manifold = merged };
            return;
        }

        output.Add(new ShapeContact { Feature = feature, Manifold = manifold });
    }

    private static void Spheres(Vector3 ca, f32 ra, Vector3 cb, f32 rb, f32 margin, ref Manifold manifold)
    {
        var delta = cb - ca;
        var distance = delta.Length();
        var separation = distance - ra - rb;
        if (separation > margin) return;
        var normal = distance > 1e-6f ? delta / distance : Vector3.UnitY;
        manifold.Normal = normal;
        manifold.Add(ca + normal * ra, cb - normal * rb, separation);
    }

    private static void SphereHull(Vector3 worldCenter, f32 radius, ConvexHull hull, in RigidTransform th, f32 margin,
        ref Manifold manifold)
    {
        var center = th.ApplyInverse(worldCenter);
        var bestFace = 0;
        var bestDistance = f32.MinValue;
        for (var f = 0; f < hull.Faces.Length; f++)
        {
            var distance = Vector3.Dot(hull.Faces[f].Normal, center) - hull.Faces[f].Offset;
            if (distance <= bestDistance) continue;
            bestDistance = distance;
            bestFace = f;
        }

        if (bestDistance - radius > margin) return;

        Vector3 onHull, outward;
        f32 separation;
        if (bestDistance <= 0)
        {
            // The centre is inside: push out through the nearest face.
            outward = hull.Faces[bestFace].Normal;
            onHull = center - outward * bestDistance;
            separation = bestDistance - radius;
        }
        else
        {
            onHull = ClosestOnHullSurface(hull, center);
            var delta = center - onHull;
            var distance = delta.Length();
            separation = distance - radius;
            if (separation > margin) return;
            outward = distance > 1e-6f ? delta / distance : hull.Faces[bestFace].Normal;
        }

        // Normal from the sphere (A) to the hull (B).
        manifold.Normal = -th.Rotate(outward);
        manifold.Add(th.Apply(center - outward * radius), th.Apply(onHull), separation);
    }

    /// <summary>The closest point on the hull's surface to a point outside it, in the hull's frame.</summary>
    private static Vector3 ClosestOnHullSurface(ConvexHull hull, Vector3 p)
    {
        var best = Vector3.Zero;
        var bestDistance = f32.MaxValue;
        for (var f = 0; f < hull.Faces.Length; f++)
        {
            var face = hull.Faces[f];
            var height = Vector3.Dot(face.Normal, p) - face.Offset;
            if (height <= 0) continue;
            var candidate = ClosestOnFace(hull, f, p - face.Normal * height, p);
            var distance = Vector3.DistanceSquared(candidate, p);
            if (distance >= bestDistance) continue;
            bestDistance = distance;
            best = candidate;
        }

        return best;
    }

    /// <summary>The point of face <paramref name="f"/> closest to <paramref name="p"/>, given p's projection onto its plane.</summary>
    private static Vector3 ClosestOnFace(ConvexHull hull, i32 f, Vector3 projected, Vector3 p)
    {
        var indices = hull.FaceIndices(f);
        var normal = hull.Faces[f].Normal;
        var inside = true;
        for (var i = 0; i < indices.Length; i++)
        {
            var v0 = hull.Vertices[indices[i]];
            var v1 = hull.Vertices[indices[(i + 1) % indices.Length]];
            if (Vector3.Dot(Vector3.Cross(v1 - v0, normal), projected - v0) <= 0) continue;
            inside = false;
            break;
        }

        if (inside) return projected;

        var best = Vector3.Zero;
        var bestDistance = f32.MaxValue;
        for (var i = 0; i < indices.Length; i++)
        {
            var candidate = Geometry.ClosestOnSegment(p, hull.Vertices[indices[i]], hull.Vertices[indices[(i + 1) % indices.Length]]);
            var distance = Vector3.DistanceSquared(candidate, p);
            if (distance >= bestDistance) continue;
            bestDistance = distance;
            best = candidate;
        }

        return best;
    }

    private static void Capsules(CapsuleShape ca, in RigidTransform ta, CapsuleShape cb, in RigidTransform tb, f32 margin,
        ref Manifold manifold)
    {
        var a0 = ta.Apply(ca.LocalBottom);
        var a1 = ta.Apply(ca.LocalTop);
        var b0 = tb.Apply(cb.LocalBottom);
        var b1 = tb.Apply(cb.LocalTop);
        Geometry.ClosestBetweenSegments(a0, a1, b0, b1, out var pa, out var pb);
        var delta = pb - pa;
        var distance = delta.Length();
        var separation = distance - ca.Radius - cb.Radius;
        if (separation > margin) return;

        Vector3 normal;
        if (distance > 1e-6f) normal = delta / distance;
        else
        {
            // Cores cross: push apart perpendicular to both.
            var cross = Vector3.Cross(a1 - a0, b1 - b0);
            normal = cross.LengthSquared() > 1e-12f ? Vector3.Normalize(cross) : Geometry.Perpendicular(SafeNormalize(a1 - a0));
            if (Vector3.Dot(normal, tb.Position - ta.Position) < 0) normal = -normal;
        }

        manifold.Normal = normal;

        var axisA = a1 - a0;
        var axisB = b1 - b0;
        var lengthA = axisA.Length();
        var lengthB = axisB.Length();
        if (lengthA > 1e-4f && lengthB > 1e-4f &&
            MathF.Abs(Vector3.Dot(axisA / lengthA, axisB / lengthB)) > 0.99f)
        {
            // Lying side by side: two points over the overlap of the segments, so they don't roll on one point.
            var direction = axisA / lengthA;
            var t0 = Math.Clamp(Vector3.Dot(b0 - a0, direction), 0, lengthA);
            var t1 = Math.Clamp(Vector3.Dot(b1 - a0, direction), 0, lengthA);
            if (MathF.Abs(t1 - t0) > 0.01f)
            {
                AddCapsulePoint(a0 + direction * t0, b0, b1, ca.Radius, cb.Radius, normal, margin, ref manifold);
                AddCapsulePoint(a0 + direction * t1, b0, b1, ca.Radius, cb.Radius, normal, margin, ref manifold);
                if (manifold.Count > 0) return;
            }
        }

        manifold.Add(pa + normal * ca.Radius, pb - normal * cb.Radius, separation);
    }

    private static void AddCapsulePoint(Vector3 onA, Vector3 b0, Vector3 b1, f32 ra, f32 rb, Vector3 normal, f32 margin,
        ref Manifold manifold)
    {
        var onB = Geometry.ClosestOnSegment(onA, b0, b1);
        var separation = Vector3.Dot(onB - onA, normal) - ra - rb;
        if (separation > margin) return;
        manifold.Add(onA + normal * ra, onB - normal * rb, separation);
    }

    private void CapsuleHull(CapsuleShape capsule, in RigidTransform tc, ConvexHull hull, in RigidTransform th, f32 margin,
        ref Manifold manifold)
    {
        // In the hull's frame.
        var p0 = th.ApplyInverse(tc.Apply(capsule.LocalBottom));
        var p1 = th.ApplyInverse(tc.Apply(capsule.LocalTop));
        var radius = capsule.Radius;

        var bestFace = -1;
        var faceSeparation = f32.MinValue;
        for (var f = 0; f < hull.Faces.Length; f++)
        {
            var face = hull.Faces[f];
            var separation = MathF.Min(Vector3.Dot(face.Normal, p0), Vector3.Dot(face.Normal, p1)) - face.Offset;
            if (separation <= faceSeparation) continue;
            faceSeparation = separation;
            bestFace = f;
        }

        var segment = p1 - p0;
        var bestEdge = -1;
        var edgeSeparation = f32.MinValue;
        var edgeAxis = Vector3.Zero;
        if (segment.LengthSquared() > 1e-10f)
        {
            for (var e = 0; e < hull.Edges.Length; e++)
            {
                var edge = hull.Edges[e];
                var v0 = hull.Vertices[edge.V0];
                var axis = Vector3.Cross(segment, hull.Vertices[edge.V1] - v0);
                var length = axis.Length();
                if (length < 1e-6f) continue;
                axis /= length;
                if (Vector3.Dot(axis, v0 - hull.Centroid) < 0) axis = -axis;
                var separation = MathF.Min(Vector3.Dot(axis, p0), Vector3.Dot(axis, p1)) - SupportDistance(hull, axis);
                if (separation <= edgeSeparation) continue;
                edgeSeparation = separation;
                edgeAxis = axis;
                bestEdge = e;
            }
        }

        if (MathF.Max(faceSeparation, edgeSeparation) - radius > margin) return;

        if (bestEdge >= 0 && edgeSeparation > faceSeparation + EdgeTolerance)
        {
            var edge = hull.Edges[bestEdge];
            Geometry.ClosestBetweenSegments(p0, p1, hull.Vertices[edge.V0], hull.Vertices[edge.V1], out var onSegment, out var onEdge);
            manifold.Normal = -th.Rotate(edgeAxis);
            manifold.Add(th.Apply(onSegment - edgeAxis * radius), th.Apply(onEdge),
                Vector3.Dot(onSegment - onEdge, edgeAxis) - radius);
            return;
        }

        var reference = hull.Faces[bestFace];
        var normal = reference.Normal;
        var c0 = p0;
        var c1 = p1;
        var indices = hull.FaceIndices(bestFace);
        var clipped = true;
        for (var i = 0; i < indices.Length && clipped; i++)
        {
            var v0 = hull.Vertices[indices[i]];
            var v1 = hull.Vertices[indices[(i + 1) % indices.Length]];
            var side = Vector3.Cross(v1 - v0, normal);
            clipped = ClipSegment(ref c0, ref c1, side, Vector3.Dot(side, v0));
        }

        manifold.Normal = -th.Rotate(normal);
        if (clipped)
        {
            AddCapsuleFacePoint(c0, reference, radius, margin, th, ref manifold);
            if (Vector3.DistanceSquared(c0, c1) > 1e-6f) AddCapsuleFacePoint(c1, reference, radius, margin, th, ref manifold);
            if (manifold.Count > 0) return;
        }

        // The segment misses the face (it hangs over an edge): one point where it comes closest.
        var nearest = Vector3.Dot(normal, p0) <= Vector3.Dot(normal, p1) ? p0 : p1;
        manifold = default;
        SphereHull(th.Apply(nearest), radius, hull, th, margin, ref manifold);
    }

    private static void AddCapsuleFacePoint(Vector3 p, HullFace face, f32 radius, f32 margin, in RigidTransform th,
        ref Manifold manifold)
    {
        var height = Vector3.Dot(face.Normal, p) - face.Offset;
        var separation = height - radius;
        if (separation > margin) return;
        manifold.Add(th.Apply(p - face.Normal * radius), th.Apply(p - face.Normal * height), separation);
    }

    /// <summary>Keeps the part of the segment with <c>dot(normal, p) ≤ offset</c>; false when nothing is left.</summary>
    private static bool ClipSegment(ref Vector3 a, ref Vector3 b, Vector3 normal, f32 offset)
    {
        var da = Vector3.Dot(normal, a) - offset;
        var db = Vector3.Dot(normal, b) - offset;
        if (da > 0 && db > 0) return false;
        if (da > 0) a += (b - a) * (da / (da - db));
        else if (db > 0) b += (a - b) * (db / (db - da));
        return true;
    }

    private static f32 SupportDistance(ConvexHull hull, Vector3 axis)
    {
        var max = f32.MinValue;
        foreach (var v in hull.Vertices) max = MathF.Max(max, Vector3.Dot(axis, v));
        return max;
    }

    private void Hulls(ConvexHull ha, in RigidTransform ta, ConvexHull hb, in RigidTransform tb, f32 margin, ref Manifold manifold)
    {
        var verticesA = ToWorld(ha, ta, ref _verticesA, ref _planesA, out var planesA);
        var verticesB = ToWorld(hb, tb, ref _verticesB, ref _planesB, out var planesB);

        var (separationA, faceA) = QueryFaces(planesA, verticesB);
        if (separationA > margin) return;
        var (separationB, faceB) = QueryFaces(planesB, verticesA);
        if (separationB > margin) return;
        var (edgeSeparation, edgeA, edgeB, edgeAxis) = QueryEdges(ha, verticesA, planesA, ta.Apply(ha.Centroid), hb, verticesB, planesB);
        if (edgeSeparation > margin) return;

        var faceSeparation = MathF.Max(separationA, separationB);
        if (ReferenceEquals(hb, _prism))
        {
            var triangleSeparation = f32.MaxValue;
            foreach (var v in verticesA) triangleSeparation = MathF.Min(triangleSeparation, planesB[0].Distance(v));
            var best = edgeA >= 0 ? MathF.Max(faceSeparation, edgeSeparation) : faceSeparation;
            if (triangleSeparation >= best - MeshFaceTolerance)
            {
                FaceContact(hb, verticesB, planesB, 0, ha, verticesA, planesA, margin, ref manifold);
                manifold.Flip();
                return;
            }
        }

        if (edgeA >= 0 && edgeSeparation > faceSeparation + EdgeTolerance)
        {
            var ea = ha.Edges[edgeA];
            var eb = hb.Edges[edgeB];
            Geometry.ClosestBetweenSegments(verticesA[ea.V0], verticesA[ea.V1], verticesB[eb.V0], verticesB[eb.V1],
                out var onA, out var onB);
            manifold.Normal = edgeAxis;
            manifold.Add(onA, onB, Vector3.Dot(onB - onA, edgeAxis));
            return;
        }

        if (separationB > separationA + EdgeTolerance * 0.1f)
        {
            FaceContact(hb, verticesB, planesB, faceB, ha, verticesA, planesA, margin, ref manifold);
            manifold.Flip();
        }
        else
            FaceContact(ha, verticesA, planesA, faceA, hb, verticesB, planesB, margin, ref manifold);
    }

    private static ReadOnlySpan<Vector3> ToWorld(ConvexHull hull, in RigidTransform transform, ref Vector3[] vertices,
        ref Plane[] planes, out ReadOnlySpan<Plane> worldPlanes)
    {
        if (vertices.Length < hull.Vertices.Length) vertices = new Vector3[hull.Vertices.Length * 2];
        if (planes.Length < hull.Faces.Length) planes = new Plane[hull.Faces.Length * 2];
        for (var i = 0; i < hull.Vertices.Length; i++) vertices[i] = transform.Apply(hull.Vertices[i]);
        for (var f = 0; f < hull.Faces.Length; f++)
        {
            var normal = transform.Rotate(hull.Faces[f].Normal);
            planes[f] = new Plane(normal, hull.Faces[f].Offset + Vector3.Dot(normal, transform.Position));
        }

        worldPlanes = planes.AsSpan(0, hull.Faces.Length);
        return vertices.AsSpan(0, hull.Vertices.Length);
    }

    private static (f32 Separation, i32 Face) QueryFaces(ReadOnlySpan<Plane> planes, ReadOnlySpan<Vector3> others)
    {
        var best = f32.MinValue;
        var bestFace = 0;
        for (var f = 0; f < planes.Length; f++)
        {
            var min = f32.MaxValue;
            foreach (var v in others) min = MathF.Min(min, planes[f].Distance(v));
            if (min <= best) continue;
            best = min;
            bestFace = f;
        }

        return (best, bestFace);
    }

    private static (f32 Separation, i32 EdgeA, i32 EdgeB, Vector3 Axis) QueryEdges(ConvexHull ha, ReadOnlySpan<Vector3> va,
        ReadOnlySpan<Plane> pa, Vector3 centerA, ConvexHull hb, ReadOnlySpan<Vector3> vb, ReadOnlySpan<Plane> pb)
    {
        var best = f32.MinValue;
        var bestA = -1;
        var bestB = -1;
        var bestAxis = Vector3.Zero;
        for (var i = 0; i < ha.Edges.Length; i++)
        {
            var ea = ha.Edges[i];
            var a0 = va[ea.V0];
            var directionA = va[ea.V1] - a0;
            var na1 = pa[ea.FaceA].Normal;
            var na2 = pa[ea.FaceB].Normal;
            for (var j = 0; j < hb.Edges.Length; j++)
            {
                var eb = hb.Edges[j];
                // Only edge pairs whose Gauss map arcs cross form a face of the Minkowski difference (Gregorius, GDC 2013).
                if (!IsMinkowskiFace(na1, na2, -pb[eb.FaceA].Normal, -pb[eb.FaceB].Normal)) continue;
                var b0 = vb[eb.V0];
                var directionB = vb[eb.V1] - b0;
                var axis = Vector3.Cross(directionA, directionB);
                var length = axis.Length();
                if (length < 1e-5f * directionA.Length() * directionB.Length()) continue;
                axis /= length;
                if (Vector3.Dot(axis, a0 - centerA) < 0) axis = -axis;
                var separation = Vector3.Dot(axis, b0 - a0);
                if (separation <= best) continue;
                // Nearly parallel edges cross in a direction that is mostly rounding. The shapes then don't face each other
                // with these edges, and the distance between them can be metres while the shapes overlap.
                separation = MathF.Min(separation, Separation(axis, va, vb));
                if (separation <= best) continue;
                best = separation;
                bestA = i;
                bestB = j;
                bestAxis = axis;
            }
        }

        return (best, bestA, bestB, bestAxis);
    }

    /// <summary>The gap between two shapes along an axis that points from A to B; negative while they overlap there.</summary>
    private static f32 Separation(Vector3 axis, ReadOnlySpan<Vector3> va, ReadOnlySpan<Vector3> vb)
    {
        var (end, start) = (f32.MinValue, f32.MaxValue);
        foreach (var v in va) end = MathF.Max(end, Vector3.Dot(axis, v));
        foreach (var v in vb) start = MathF.Min(start, Vector3.Dot(axis, v));
        return start - end;
    }

    private static bool IsMinkowskiFace(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        var bxa = Vector3.Cross(b, a);
        var dxc = Vector3.Cross(d, c);
        var cba = Vector3.Dot(c, bxa);
        var dba = Vector3.Dot(d, bxa);
        var adc = Vector3.Dot(a, dxc);
        var bdc = Vector3.Dot(b, dxc);
        return cba * dba < 0 && adc * bdc < 0 && cba * bdc > 0;
    }

    /// <summary>Clips the incident face against the reference face's sides; normal points from reference to incident.</summary>
    private void FaceContact(ConvexHull reference, ReadOnlySpan<Vector3> referenceVertices, ReadOnlySpan<Plane> referencePlanes,
        i32 referenceFace, ConvexHull incident, ReadOnlySpan<Vector3> incidentVertices, ReadOnlySpan<Plane> incidentPlanes,
        f32 margin, ref Manifold manifold)
    {
        var plane = referencePlanes[referenceFace];
        var incidentFace = 0;
        var mostAgainst = f32.MaxValue;
        for (var f = 0; f < incidentPlanes.Length; f++)
        {
            var alignment = Vector3.Dot(incidentPlanes[f].Normal, plane.Normal);
            if (alignment >= mostAgainst) continue;
            mostAgainst = alignment;
            incidentFace = f;
        }

        var input = _clipIn.AsSpan();
        var output = _clipOut.AsSpan();
        var count = 0;
        foreach (var index in incident.FaceIndices(incidentFace))
            if (count < MaxClipPoints) input[count++] = incidentVertices[index];

        var sides = reference.FaceIndices(referenceFace);
        for (var i = 0; i < sides.Length && count > 0; i++)
        {
            var v0 = referenceVertices[sides[i]];
            var v1 = referenceVertices[sides[(i + 1) % sides.Length]];
            var side = Vector3.Cross(v1 - v0, plane.Normal);
            count = ClipPolygon(input[..count], output, side, Vector3.Dot(side, v0));
            var swap = input;
            input = output;
            output = swap;
        }

        manifold.Normal = plane.Normal;
        Span<ManifoldPoint> candidates = stackalloc ManifoldPoint[MaxClipPoints];
        var kept = 0;
        for (var i = 0; i < count; i++)
        {
            var separation = plane.Distance(input[i]);
            if (separation > margin) continue;
            candidates[kept++] = new ManifoldPoint
            {
                PointA = input[i] - plane.Normal * separation,
                PointB = input[i],
                Separation = separation,
            };
        }

        ReduceTo4(candidates[..kept], plane.Normal, ref manifold);
    }

    /// <summary>Sutherland-Hodgman against one plane: keeps <c>dot(normal, p) ≤ offset</c>.</summary>
    private static i32 ClipPolygon(ReadOnlySpan<Vector3> input, Span<Vector3> output, Vector3 normal, f32 offset)
    {
        var count = 0;
        for (var i = 0; i < input.Length; i++)
        {
            var a = input[i];
            var b = input[(i + 1) % input.Length];
            var da = Vector3.Dot(normal, a) - offset;
            var db = Vector3.Dot(normal, b) - offset;
            if ((da <= 0) != (db <= 0) && count < output.Length) output[count++] = a + (b - a) * (da / (da - db));
            if (db <= 0 && count < output.Length) output[count++] = b;
        }

        return count;
    }

    /// <summary>
    /// Keeps at most four points that span the contact area: the deepest, the one farthest from it, the one making the
    /// largest triangle with those, and the one farthest outside that triangle.
    /// </summary>
    private static void ReduceTo4(ReadOnlySpan<ManifoldPoint> points, Vector3 normal, ref Manifold manifold)
    {
        if (points.Length <= Manifold.MaxPoints)
        {
            foreach (var p in points) manifold.Add(p.PointA, p.PointB, p.Separation);
            return;
        }

        var a = 0;
        for (var i = 1; i < points.Length; i++)
            if (points[i].Separation < points[a].Separation) a = i;

        var b = a;
        f32 farthest = -1;
        for (var i = 0; i < points.Length; i++)
        {
            var distance = Vector3.DistanceSquared(points[i].PointB, points[a].PointB);
            if (distance <= farthest) continue;
            farthest = distance;
            b = i;
        }

        var c = a;
        f32 largest = -1;
        f32 signedArea = 0;
        for (var i = 0; i < points.Length; i++)
        {
            var area = Area(points[a].PointB, points[b].PointB, points[i].PointB, normal);
            if (MathF.Abs(area) <= largest) continue;
            largest = MathF.Abs(area);
            signedArea = area;
            c = i;
        }

        // With abc wound counter-clockwise about the normal, a point outside an edge gives a negative area there.
        if (signedArea < 0) (b, c) = (c, b);
        var d = -1;
        f32 mostOutside = 0;
        for (var i = 0; i < points.Length; i++)
        {
            var pa = points[a].PointB;
            var pb = points[b].PointB;
            var pc = points[c].PointB;
            var p = points[i].PointB;
            var outside = MathF.Min(Area(pa, pb, p, normal), MathF.Min(Area(pb, pc, p, normal), Area(pc, pa, p, normal)));
            if (outside >= mostOutside) continue;
            mostOutside = outside;
            d = i;
        }

        manifold.Add(points[a].PointA, points[a].PointB, points[a].Separation);
        if (b != a) manifold.Add(points[b].PointA, points[b].PointB, points[b].Separation);
        if (c != a && c != b) manifold.Add(points[c].PointA, points[c].PointB, points[c].Separation);
        if (d >= 0) manifold.Add(points[d].PointA, points[d].PointB, points[d].Separation);
    }

    private static f32 Area(Vector3 a, Vector3 b, Vector3 c, Vector3 normal) => Vector3.Dot(Vector3.Cross(b - a, c - a), normal);

    private static Vector3 SafeNormalize(Vector3 v)
    {
        var length = v.Length();
        return length > 1e-9f ? v / length : Vector3.UnitY;
    }
}
