using System.Numerics;

namespace Engine.Common.Physics;

public enum ShapeKind : u8
{
    Sphere,
    Capsule,
    Hull,

    /// <summary>After the convex kinds, so the narrowphase sees it second against them.</summary>
    Compound,

    /// <summary>Last, so the narrowphase always sees it as the second shape.</summary>
    Mesh,
}

/// <summary>Mass, centre of mass and inertia about that centre, in the shape's frame.</summary>
public readonly record struct MassProperties(f32 Mass, Vector3 Center, Matrix3 Inertia);

/// <summary>
/// The geometry of a body, in the body's local frame. Immutable, so one shape can serve any number of bodies.
/// </summary>
/// <remarks>The kind is an enum rather than type tests because the narrowphase dispatches on pairs of kinds.</remarks>
public abstract class Shape
{
    private protected Shape() { }

    public abstract ShapeKind Kind { get; }

    public abstract MassProperties ComputeMass(f32 density);

    public abstract Aabb ComputeBounds(in RigidTransform transform);

    /// <summary>The largest distance of the surface from <paramref name="localPoint"/>; bounds how far a turn moves it.</summary>
    public abstract f32 ExtentFrom(Vector3 localPoint);
}

public sealed class SphereShape(f32 radius) : Shape
{
    public f32 Radius { get; } = radius > 0 ? radius : throw new ArgumentOutOfRangeException(nameof(radius));

    public override ShapeKind Kind => ShapeKind.Sphere;

    public override MassProperties ComputeMass(f32 density)
    {
        var mass = density * 4f / 3f * MathF.PI * Radius * Radius * Radius;
        return new MassProperties(mass, Vector3.Zero, Matrix3.Diagonal(new Vector3(0.4f * mass * Radius * Radius)));
    }

    public override Aabb ComputeBounds(in RigidTransform transform) => Aabb.Around(transform.Position, new Vector3(Radius));

    public override f32 ExtentFrom(Vector3 localPoint) => localPoint.Length() + Radius;
}

/// <summary>A segment along the local Y axis from <c>-HalfHeight</c> to <c>+HalfHeight</c>, grown by <c>Radius</c>.</summary>
public sealed class CapsuleShape : Shape
{
    public CapsuleShape(f32 halfHeight, f32 radius)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(halfHeight);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(radius);
        HalfHeight = halfHeight;
        Radius = radius;
    }

    public f32 HalfHeight { get; }
    public f32 Radius { get; }

    public override ShapeKind Kind => ShapeKind.Capsule;

    public Vector3 LocalTop => new(0, HalfHeight, 0);
    public Vector3 LocalBottom => new(0, -HalfHeight, 0);

    public override MassProperties ComputeMass(f32 density)
    {
        f32 r = Radius, h = HalfHeight, r2 = r * r;
        var cylinder = density * MathF.PI * r2 * 2 * h;
        var caps = density * 4f / 3f * MathF.PI * r2 * r;
        var axial = cylinder * r2 / 2 + caps * 0.4f * r2;
        var lateral = cylinder * (h * h / 3 + r2 / 4) + caps * (0.4f * r2 + h * h + 0.75f * h * r);
        return new MassProperties(cylinder + caps, Vector3.Zero, Matrix3.Diagonal(new Vector3(lateral, axial, lateral)));
    }

    public override Aabb ComputeBounds(in RigidTransform transform)
    {
        var a = transform.Apply(LocalTop);
        var b = transform.Apply(LocalBottom);
        var radius = new Vector3(Radius);
        return new Aabb(Vector3.Min(a, b) - radius, Vector3.Max(a, b) + radius);
    }

    public override f32 ExtentFrom(Vector3 localPoint) =>
        MathF.Max((LocalTop - localPoint).Length(), (LocalBottom - localPoint).Length()) + Radius;
}

/// <param name="Normal">Unit outward normal, local.</param>
/// <param name="Offset">The plane is <c>dot(Normal, x) = Offset</c>.</param>
/// <param name="First">First index into <see cref="ConvexHull.FaceVertices"/>; the face's vertices are counter-clockwise seen from outside.</param>
public readonly record struct HullFace(Vector3 Normal, f32 Offset, i32 First, i32 Count);

/// <summary>An edge between two faces; <c>FaceA</c> lies on the left of <c>V0 → V1</c> seen from outside.</summary>
public readonly record struct HullEdge(i32 V0, i32 V1, i32 FaceA, i32 FaceB);

/// <summary>
/// A closed convex polyhedron: boxes, and later the convex pieces destruction cuts. Built from faces, not from a point
/// cloud, because a cut already knows its faces.
/// </summary>
public sealed class ConvexHull : Shape
{
    private ConvexHull(Vector3[] vertices, HullFace[] faces, i32[] faceVertices, HullEdge[] edges)
    {
        Vertices = vertices;
        Faces = faces;
        FaceVertices = faceVertices;
        Edges = edges;
        var sum = Vector3.Zero;
        foreach (var v in vertices) sum += v;
        Centroid = sum / vertices.Length;
    }

    public override ShapeKind Kind => ShapeKind.Hull;

    public IReadOnlyList<Vector3> VertexList => Vertices;

    internal Vector3[] Vertices { get; }
    internal HullFace[] Faces { get; }
    internal i32[] FaceVertices { get; }
    internal HullEdge[] Edges { get; }

    /// <summary>The mean of the vertices: inside the hull, which is all the narrowphase needs it for.</summary>
    internal Vector3 Centroid { get; private set; }

    public i32 VertexCount => Vertices.Length;
    public i32 FaceCount => Faces.Length;

    /// <summary>The vertex indices of a face, counter-clockwise seen from outside.</summary>
    public ReadOnlySpan<i32> FaceIndices(i32 face) => FaceVertices.AsSpan(Faces[face].First, Faces[face].Count);

    /// <summary>A face's outward unit normal.</summary>
    public Vector3 FaceNormal(i32 face) => Faces[face].Normal;

    /// <summary>
    /// A triangle and the prism <c>depth</c> behind it, for colliding with one mesh triangle. Faces: 0 the triangle,
    /// 1 its back, 2..4 the sides. The topology never changes, so <see cref="SetPrism"/> only moves vertices.
    /// </summary>
    internal static ConvexHull Prism() =>
        FromPolyhedron([new(0, 0, 0), new(1, 0, 0), new(0, 0, -1), new(0, -1, 0), new(1, -1, 0), new(0, -1, -1)],
            [[0, 1, 2], [3, 5, 4], [0, 3, 4, 1], [1, 4, 5, 2], [2, 5, 3, 0]]);

    /// <summary>Reshapes a <see cref="Prism"/>: <paramref name="normal"/> is the unit normal of a, b, c (counter-clockwise).</summary>
    internal void SetPrism(Vector3 a, Vector3 b, Vector3 c, Vector3 normal, f32 depth)
    {
        var back = normal * depth;
        Vertices[0] = a;
        Vertices[1] = b;
        Vertices[2] = c;
        Vertices[3] = a - back;
        Vertices[4] = b - back;
        Vertices[5] = c - back;
        var center = (a + b + c) / 3;
        Faces[0] = Faces[0] with { Normal = normal, Offset = Vector3.Dot(normal, a) };
        Faces[1] = Faces[1] with { Normal = -normal, Offset = Vector3.Dot(-normal, a - back) };
        Faces[2] = Side(Faces[2], a, b);
        Faces[3] = Side(Faces[3], b, c);
        Faces[4] = Side(Faces[4], c, a);
        Centroid = center - back * 0.5f;

        HullFace Side(HullFace face, Vector3 from, Vector3 to)
        {
            var outward = Vector3.Normalize(Vector3.Cross(to - from, normal));
            if (Vector3.Dot(outward, center - from) > 0) outward = -outward;
            return face with { Normal = outward, Offset = Vector3.Dot(outward, from) };
        }
    }

    /// <summary>This hull moved and turned by <paramref name="transform"/>: the same faces, placed elsewhere.</summary>
    public ConvexHull Transformed(in RigidTransform transform)
    {
        var vertices = new Vector3[Vertices.Length];
        for (var i = 0; i < vertices.Length; i++) vertices[i] = transform.Apply(Vertices[i]);
        var faces = new HullFace[Faces.Length];
        for (var f = 0; f < faces.Length; f++)
        {
            var normal = transform.Rotate(Faces[f].Normal);
            faces[f] = Faces[f] with { Normal = normal, Offset = Faces[f].Offset + Vector3.Dot(normal, transform.Position) };
        }

        // The topology doesn't change, so the face loops and edges are shared.
        return new ConvexHull(vertices, faces, FaceVertices, Edges);
    }

    public static ConvexHull Box(Vector3 halfExtents)
    {
        if (halfExtents.X <= 0 || halfExtents.Y <= 0 || halfExtents.Z <= 0)
            throw new ArgumentOutOfRangeException(nameof(halfExtents), halfExtents, "A box needs positive half extents.");
        var vertices = new Vector3[8];
        for (var i = 0; i < 8; i++)
            vertices[i] = new Vector3((i & 1) != 0 ? halfExtents.X : -halfExtents.X,
                (i & 2) != 0 ? halfExtents.Y : -halfExtents.Y, (i & 4) != 0 ? halfExtents.Z : -halfExtents.Z);
        return FromPolyhedron(vertices, [[1, 3, 7, 5], [0, 4, 6, 2], [2, 6, 7, 3], [0, 1, 5, 4], [4, 5, 7, 6], [0, 2, 3, 1]]);
    }

    /// <summary>
    /// A hull from its faces, each a loop of vertex indices, counter-clockwise seen from outside. Throws if the faces
    /// don't close the hull, a face isn't flat, or the hull isn't convex.
    /// </summary>
    public static ConvexHull FromPolyhedron(ReadOnlySpan<Vector3> vertices, ReadOnlySpan<i32[]> faces)
    {
        if (vertices.Length < 4 || faces.Length < 4)
            throw new ArgumentException("A hull needs at least four vertices and four faces.");

        var vertexArray = vertices.ToArray();
        var hullFaces = new HullFace[faces.Length];
        var faceVertices = new List<i32>();
        var edgeFaces = new Dictionary<(i32, i32), i32>();
        var edges = new List<HullEdge>();
        var tolerance = 1e-4f * MathF.Max(1, MaxAbs(vertexArray));

        for (var f = 0; f < faces.Length; f++)
        {
            var loop = faces[f];
            if (loop.Length < 3) throw new ArgumentException($"Face {f} has fewer than three vertices.");

            // Newell's method: robust for slightly non-planar loops.
            var normal = Vector3.Zero;
            var center = Vector3.Zero;
            for (var i = 0; i < loop.Length; i++)
            {
                var a = vertexArray[loop[i]];
                var b = vertexArray[loop[(i + 1) % loop.Length]];
                normal += new Vector3((a.Y - b.Y) * (a.Z + b.Z), (a.Z - b.Z) * (a.X + b.X), (a.X - b.X) * (a.Y + b.Y));
                center += a;
            }

            if (normal.LengthSquared() < 1e-20f) throw new ArgumentException($"Face {f} has no area.");
            normal = Vector3.Normalize(normal);
            center /= loop.Length;
            var offset = Vector3.Dot(normal, center);
            foreach (var index in loop)
                if (MathF.Abs(Vector3.Dot(normal, vertexArray[index]) - offset) > tolerance)
                    throw new ArgumentException($"Face {f} is not flat.");

            hullFaces[f] = new HullFace(normal, offset, faceVertices.Count, loop.Length);
            faceVertices.AddRange(loop);

            for (var i = 0; i < loop.Length; i++)
            {
                var v0 = loop[i];
                var v1 = loop[(i + 1) % loop.Length];
                if (edgeFaces.Remove((v1, v0), out var other))
                    edges.Add(new HullEdge(v1, v0, other, f));
                else if (!edgeFaces.TryAdd((v0, v1), f))
                    throw new ArgumentException($"Edge {v0}-{v1} is used twice in the same direction; check the winding.");
            }
        }

        if (edgeFaces.Count != 0) throw new ArgumentException("The faces don't close the hull.");

        foreach (var face in hullFaces)
        foreach (var v in vertexArray)
            if (Vector3.Dot(face.Normal, v) - face.Offset > tolerance)
                throw new ArgumentException("The hull is not convex, or a face is wound clockwise.");

        return new ConvexHull(vertexArray, hullFaces, faceVertices.ToArray(), edges.ToArray());
    }

    public override MassProperties ComputeMass(f32 density)
    {
        // Sums tetrahedra (origin, face triangle) with the covariance method of Blow and Binstock, "How to find the
        // inertia tensor (or other mass properties) of a 3D solid body represented by a triangle mesh".
        var canonical = new Matrix3(new Vector3(2, 1, 1), new Vector3(1, 2, 1), new Vector3(1, 1, 2)) * (1f / 120f);
        var covariance = Matrix3.Zero;
        f32 volume = 0;
        var weightedCenter = Vector3.Zero;
        for (var f = 0; f < Faces.Length; f++)
        {
            var loop = FaceIndices(f);
            var a = Vertices[loop[0]];
            for (var i = 1; i + 1 < loop.Length; i++)
            {
                var b = Vertices[loop[i]];
                var c = Vertices[loop[i + 1]];
                var m = Matrix3.FromColumns(a, b, c);
                var det = Vector3.Dot(a, Vector3.Cross(b, c));
                covariance += m * canonical * m.Transposed * det;
                volume += det / 6;
                weightedCenter += det / 6 * (a + b + c) / 4;
            }
        }

        var mass = density * volume;
        var center = weightedCenter / volume;
        covariance = covariance * density - Matrix3.Outer(center, center) * mass;
        var inertia = Matrix3.Identity * covariance.Trace - covariance;
        return new MassProperties(mass, center, inertia);
    }

    public override Aabb ComputeBounds(in RigidTransform transform)
    {
        var min = new Vector3(f32.MaxValue);
        var max = new Vector3(f32.MinValue);
        foreach (var v in Vertices)
        {
            var w = transform.Apply(v);
            min = Vector3.Min(min, w);
            max = Vector3.Max(max, w);
        }

        return new Aabb(min, max);
    }

    public override f32 ExtentFrom(Vector3 localPoint)
    {
        f32 max = 0;
        foreach (var v in Vertices) max = MathF.Max(max, (v - localPoint).LengthSquared());
        return MathF.Sqrt(max);
    }

    private static f32 MaxAbs(Vector3[] vertices)
    {
        f32 max = 0;
        foreach (var v in vertices) max = MathF.Max(max, MathF.Max(MathF.Abs(v.X), MathF.Max(MathF.Abs(v.Y), MathF.Abs(v.Z))));
        return max;
    }
}

/// <summary>A convex shape placed in a <see cref="CompoundShape"/>'s frame.</summary>
public readonly record struct CompoundChild(Shape Shape, RigidTransform Transform);

/// <summary>
/// Several convex shapes moving as one body, such as the pieces of a wall that came loose together. Children are
/// spheres, capsules or hulls in the compound's frame; a body gets one contact per touching child.
/// </summary>
public sealed class CompoundShape : Shape
{
    public CompoundShape(IReadOnlyList<CompoundChild> children)
    {
        if (children.Count == 0) throw new ArgumentException("A compound needs at least one child.", nameof(children));
        foreach (var child in children)
            if (child.Shape.Kind is not (ShapeKind.Sphere or ShapeKind.Capsule or ShapeKind.Hull))
                throw new ArgumentException($"A compound's children are convex, not {child.Shape.Kind}.", nameof(children));
        Children = [.. children];
    }

    public override ShapeKind Kind => ShapeKind.Compound;

    public CompoundChild[] Children { get; }

    /// <summary>The children's masses added, their inertia moved to the common centre of mass (parallel axes).</summary>
    public override MassProperties ComputeMass(f32 density)
    {
        f32 mass = 0;
        var weighted = Vector3.Zero;
        Span<MassProperties> parts = Children.Length <= 64 ? stackalloc MassProperties[Children.Length] : new MassProperties[Children.Length];
        for (var i = 0; i < Children.Length; i++)
        {
            var child = Children[i];
            var m = child.Shape.ComputeMass(density);
            parts[i] = m with { Center = child.Transform.Apply(m.Center), Inertia = m.Inertia.Rotated(child.Transform.Rotation) };
            mass += m.Mass;
            weighted += parts[i].Center * m.Mass;
        }

        var center = weighted / mass;
        var inertia = Matrix3.Zero;
        foreach (var part in parts)
        {
            var r = part.Center - center;
            inertia += part.Inertia + (Matrix3.Identity * Vector3.Dot(r, r) - Matrix3.Outer(r, r)) * part.Mass;
        }

        return new MassProperties(mass, center, inertia);
    }

    public override Aabb ComputeBounds(in RigidTransform transform)
    {
        var bounds = Children[0].Shape.ComputeBounds(transform.Child(Children[0].Transform));
        for (var i = 1; i < Children.Length; i++)
        {
            var b = Children[i].Shape.ComputeBounds(transform.Child(Children[i].Transform));
            bounds = new Aabb(Vector3.Min(bounds.Min, b.Min), Vector3.Max(bounds.Max, b.Max));
        }

        return bounds;
    }

    public override f32 ExtentFrom(Vector3 localPoint)
    {
        f32 extent = 0;
        foreach (var child in Children)
            extent = MathF.Max(extent, child.Shape.ExtentFrom(child.Transform.ApplyInverse(localPoint)));
        return extent;
    }
}
