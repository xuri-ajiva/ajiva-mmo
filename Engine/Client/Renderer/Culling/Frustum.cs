using System.Numerics;

namespace Engine.Client.Renderer.Culling;

/// <summary>
/// The six planes of a view-projection's clip volume, for culling world-space boxes. The matrix is in
/// System.Numerics order (applied to row vectors) with depth from 0 to 1, as WebGPU clips.
/// The planes come straight from the matrix rows, so "near" is the z >= 0 plane and "far" the w - z >= 0 plane.
/// That holds for standard depth only: with a reversed-depth projection the z >= 0 plane is the far one. Culling
/// tests all six planes, so it is correct either way; only <see cref="WithoutNear"/> depends on the depth direction.
/// </summary>
public readonly struct Frustum
{
    // Each plane is (normal, d) with the inside where dot(normal, p) + d >= 0; not normalized, only signs are used.
    private readonly Vector4 _left, _right, _bottom, _top, _near, _far;

    private Frustum(Vector4 left, Vector4 right, Vector4 bottom, Vector4 top, Vector4 near, Vector4 far) =>
        (_left, _right, _bottom, _top, _near, _far) = (left, right, bottom, top, near, far);

    public Frustum(Matrix4x4 viewProjection)
    {
        var m = viewProjection;
        var x = new Vector4(m.M11, m.M21, m.M31, m.M41);
        var y = new Vector4(m.M12, m.M22, m.M32, m.M42);
        var z = new Vector4(m.M13, m.M23, m.M33, m.M43);
        var w = new Vector4(m.M14, m.M24, m.M34, m.M44);
        (_left, _right, _bottom, _top, _near, _far) = (w + x, w - x, w + y, w - y, z, w - z);
    }

    /// <summary>The volume of a box, for views that look everywhere.</summary>
    public static Frustum Box(Vector3 min, Vector3 max) => new(
        new Vector4(1, 0, 0, -min.X), new Vector4(-1, 0, 0, max.X), new Vector4(0, 1, 0, -min.Y),
        new Vector4(0, -1, 0, max.Y), new Vector4(0, 0, 1, -min.Z), new Vector4(0, 0, -1, max.Z));

    /// <summary>A pyramid around a cone.</summary>
    /// <param name="direction">Of length 1.</param>
    /// <param name="angle">Between the direction and the cone's side, in radians; less than a right angle.</param>
    public static Frustum Cone(Vector3 position, Vector3 direction, f32 angle, f32 near, f32 far)
    {
        var up = MathF.Abs(direction.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        return new Frustum(Matrix4x4.CreateLookAt(position, position + direction, up) *
                           Matrix4x4.CreatePerspectiveFieldOfView(2 * angle, 1, near, far));
    }

    public const i32 PlaneCount = 6;

    /// <summary>Writes the planes with unit normals, near and far last, for tests that need distances.</summary>
    public void CopyPlanes(Span<Vector4> planes)
    {
        ReadOnlySpan<Vector4> source = [_left, _right, _bottom, _top, _near, _far];
        for (var i = 0; i < PlaneCount; i++)
            planes[i] = source[i] / new Vector3(source[i].X, source[i].Y, source[i].Z).Length();
    }

    /// <summary>
    /// The same volume reaching back without end behind its near plane. Only for standard-depth matrices, such as the
    /// sun's shadow cascades: with a reversed-depth matrix it would drop the far plane instead.
    /// </summary>
    public Frustum WithoutNear() => new(_left, _right, _bottom, _top, new Vector4(0, 0, 0, 1), _far);

    /// <summary>
    /// Whether the box may be visible. Conservative: a box near a frustum corner can pass while wholly outside, never
    /// the other way round.
    /// </summary>
    public bool Intersects(Vector3 min, Vector3 max) =>
        !Outside(_left, min, max) && !Outside(_right, min, max) && !Outside(_bottom, min, max) &&
        !Outside(_top, min, max) && !Outside(_near, min, max) && !Outside(_far, min, max);

    /// <summary>Whether even the box corner furthest along the plane's normal lies behind it.</summary>
    private static bool Outside(Vector4 plane, Vector3 min, Vector3 max)
    {
        var corner = new Vector3(plane.X >= 0 ? max.X : min.X, plane.Y >= 0 ? max.Y : min.Y,
            plane.Z >= 0 ? max.Z : min.Z);
        return plane.X * corner.X + plane.Y * corner.Y + plane.Z * corner.Z + plane.W < 0;
    }
}
