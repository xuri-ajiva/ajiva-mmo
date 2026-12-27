using System.Numerics;
using Engine.Common.Physics;
using Xunit;

namespace Tests.Common.Physics;

/// <summary>Mass properties and contact manifolds, without stepping a world. Many cases per test, each named in its message.</summary>
public sealed class ShapeAndContactTests
{
    private const f32 Margin = 0.02f;

    [Fact]
    public void MassPropertiesMatchClosedForms()
    {
        var box = ConvexHull.Box(new Vector3(1, 2, 3)).ComputeMass(1);
        Assert.Equal(48, box.Mass, 3);
        AssertNear(Vector3.Zero, box.Center, 1e-4f, "box centre");
        // I = m/12 * (b² + c²) with full side lengths 2, 4, 6.
        AssertNear(new Vector3(48f / 12 * (16 + 36), 48f / 12 * (4 + 36), 48f / 12 * (4 + 16)),
            new Vector3(box.Inertia.Row0.X, box.Inertia.Row1.Y, box.Inertia.Row2.Z), 0.05f, "box inertia");
        Assert.True(MathF.Abs(box.Inertia.Row0.Y) < 1e-3f, "box inertia has no products");

        var shifted = Tetrahedron(new Vector3(10, 0, 0)).ComputeMass(6);
        Assert.Equal(1, shifted.Mass, 3); // volume 1/6, density 6
        AssertNear(new Vector3(10.25f, 0.25f, 0.25f), shifted.Center, 1e-4f, "tetrahedron centre");

        var sphere = new SphereShape(2).ComputeMass(1);
        Assert.Equal(4f / 3 * MathF.PI * 8, sphere.Mass, 3);

        var capsule = new CapsuleShape(1, 0.5f).ComputeMass(1);
        Assert.Equal(MathF.PI * 0.25f * 2 + 4f / 3 * MathF.PI * 0.125f, capsule.Mass, 3);
        Assert.True(capsule.Inertia.Row0.X > capsule.Inertia.Row1.Y, "a capsule turns more easily about its axis");
    }

    [Fact]
    public void HullsRejectBadInput()
    {
        var cube = ConvexHull.Box(Vector3.One);
        Vector3[] vertices = [.. cube.VertexList];
        i32[][] faces = [[1, 3, 7, 5], [0, 4, 6, 2], [2, 6, 7, 3], [0, 1, 5, 4], [4, 5, 7, 6], [0, 2, 3, 1]];

        Assert.Throws<ArgumentException>(() => ConvexHull.FromPolyhedron(vertices, faces[..5])); // open
        Assert.Throws<ArgumentException>(() => ConvexHull.FromPolyhedron(vertices,
            [faces[0], faces[1], faces[2], faces[3], faces[4], [0, 1, 3, 2]])); // one face wound the wrong way

        var dented = vertices.ToArray();
        dented[7] = new Vector3(0.5f, 0.5f, 0.5f);
        Assert.Throws<ArgumentException>(() => ConvexHull.FromPolyhedron(dented, faces)); // faces no longer flat

        // The same dent with the faces around it split into flat triangles: closed and flat, but concave.
        Assert.Throws<ArgumentException>(() => ConvexHull.FromPolyhedron(dented,
            [[1, 3, 7], [1, 7, 5], faces[1], [2, 6, 7], [2, 7, 3], faces[3], [4, 5, 7], [4, 7, 6], faces[5]]));
    }

    [Fact]
    public void ManifoldsForEveryPairOfShapes()
    {
        var narrowphase = new Narrowphase();
        var box = ConvexHull.Box(new Vector3(0.5f));
        var ground = ConvexHull.Box(new Vector3(5, 1, 5));
        var sphere = new SphereShape(0.5f);
        var capsule = new CapsuleShape(0.5f, 0.25f);
        var groundAt = new RigidTransform(new Vector3(0, -1, 0), Quaternion.Identity);
        var lying = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2);

        // Box resting 1 cm into the ground: a full face, four points.
        var m = Collide(narrowphase, ground, groundAt, box, At(0, 0.49f, 0));
        Assert.Equal(4, m.Count);
        AssertNear(Vector3.UnitY, m.Normal, 1e-4f, "box on ground: normal from ground to box");
        Assert.Equal(-0.01f, m.MinSeparation, 3);

        // The same pair the other way round flips the normal.
        m = Collide(narrowphase, box, At(0, 0.49f, 0), ground, groundAt);
        AssertNear(-Vector3.UnitY, m.Normal, 1e-4f, "ground under box: flipped normal");

        // Hovering within the margin: speculative points with positive separation; beyond it, nothing.
        m = Collide(narrowphase, ground, groundAt, box, At(0, 0.51f, 0));
        Assert.Equal(4, m.Count);
        Assert.Equal(0.01f, m.MinSeparation, 3);
        Assert.Equal(0, Collide(narrowphase, ground, groundAt, box, At(0, 0.6f, 0)).Count);

        // Box standing on an edge (turned 45° about Z): the edge's two ends.
        var onEdge = new RigidTransform(new Vector3(0, MathF.Sqrt(0.5f) - 0.01f, 0),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4));
        m = Collide(narrowphase, ground, groundAt, box, onEdge);
        Assert.Equal(2, m.Count);
        AssertNear(Vector3.UnitY, m.Normal, 1e-3f, "box on edge: normal");

        // Two boxes crossed edge to edge, one turned about Y and one about X: a single point between the edges.
        var upper = new RigidTransform(new Vector3(0, 2 * MathF.Sqrt(0.5f) - 0.01f, 0),
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 4));
        var lower = new RigidTransform(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4));
        m = Collide(narrowphase, box, lower, box, upper);
        Assert.Equal(1, m.Count);
        AssertNear(Vector3.UnitY, m.Normal, 1e-3f, "crossed edges: normal");
        Assert.Equal(-0.01f, m.MinSeparation, 3);

        // Sphere on the ground, and sphere whose centre is inside a box.
        m = Collide(narrowphase, sphere, At(1, 0.49f, 1), ground, groundAt);
        Assert.Equal(1, m.Count);
        AssertNear(-Vector3.UnitY, m.Normal, 1e-4f, "sphere on ground: normal from sphere to ground");
        Assert.Equal(-0.01f, m.MinSeparation, 3);
        m = Collide(narrowphase, sphere, At(0, 0.3f, 0), box, At(0, 0, 0));
        Assert.Equal(1, m.Count);
        AssertNear(-Vector3.UnitY, m.Normal, 1e-4f, "sphere inside box: pushed out through the nearest face");

        // Sphere at a box corner: normal along the diagonal.
        m = Collide(narrowphase, sphere, At(0.8f, 0.8f, 0.8f), box, At(0, 0, 0));
        AssertNear(-Vector3.Normalize(Vector3.One), m.Normal, 1e-3f, "sphere at corner");

        // Capsule lying on the ground: two points; standing on it: one.
        m = Collide(narrowphase, capsule, new RigidTransform(new Vector3(0, 0.24f, 0), lying), ground, groundAt);
        Assert.Equal(2, m.Count);
        Assert.Equal(-0.01f, m.MinSeparation, 3);
        m = Collide(narrowphase, capsule, At(0, 0.74f, 0), ground, groundAt);
        Assert.Equal(1, m.Count);
        Assert.Equal(-0.01f, m.MinSeparation, 3);

        // Capsule lying across a box edge, hanging over it: still a contact.
        m = Collide(narrowphase, capsule, new RigidTransform(new Vector3(0.6f, 0.74f, 0), lying), box, At(0, 0, 0));
        Assert.True(m.Count >= 1, "capsule over a box edge");
        Assert.True(m.MinSeparation < 0.01f && m.MinSeparation > -0.05f, $"capsule over edge separation {m.MinSeparation}");

        // Capsules side by side: two points; crossed: one; sphere against capsule: one.
        m = Collide(narrowphase, capsule, new RigidTransform(Vector3.Zero, lying), capsule,
            new RigidTransform(new Vector3(0, 0.49f, 0), lying));
        Assert.Equal(2, m.Count);
        m = Collide(narrowphase, capsule, new RigidTransform(Vector3.Zero, lying), capsule,
            new RigidTransform(new Vector3(0, 0.49f, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2)));
        Assert.Equal(1, m.Count);
        m = Collide(narrowphase, sphere, At(0, 1.24f, 0), capsule, At(0, 0, 0));
        Assert.Equal(1, m.Count);
        AssertNear(-Vector3.UnitY, m.Normal, 1e-4f, "sphere on capsule");

        // Spheres apart beyond the margin, and exactly on top of each other.
        Assert.Equal(0, Collide(narrowphase, sphere, At(0, 0, 0), sphere, At(1.1f, 0, 0)).Count);
        Assert.Equal(1, Collide(narrowphase, sphere, At(0, 0, 0), sphere, At(0, 0, 0)).Count);
    }

    private static Manifold Collide(Narrowphase narrowphase, Shape a, RigidTransform ta, Shape b, RigidTransform tb)
    {
        narrowphase.Collide(a, ta, b, tb, Margin, out var manifold);
        return manifold;
    }

    private static RigidTransform At(f32 x, f32 y, f32 z) => new(new Vector3(x, y, z), Quaternion.Identity);

    private static ConvexHull Tetrahedron(Vector3 offset) => ConvexHull.FromPolyhedron(
        [offset, offset + Vector3.UnitX, offset + Vector3.UnitY, offset + Vector3.UnitZ],
        [[0, 2, 1], [0, 1, 3], [0, 3, 2], [1, 2, 3]]);

    internal static void AssertNear(Vector3 expected, Vector3 actual, f32 tolerance, string what) =>
        Assert.True(Vector3.Distance(expected, actual) <= tolerance, $"{what}: expected {expected}, got {actual}");
}
