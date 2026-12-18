using System.Numerics;

namespace Client.Renderer.Culling;

/// <summary>
/// The six planes of a view-projection's clip volume, for culling world-space boxes. The matrix is in
/// System.Numerics order (applied to row vectors) with depth from 0 to 1, as WebGPU clips.
/// </summary>
public readonly struct Frustum
{
    // Each plane is (normal, d) with the inside where dot(normal, p) + d >= 0; not normalized, only signs are used.
    private readonly Vector4 _left, _right, _bottom, _top, _near, _far;

    public Frustum(Matrix4x4 viewProjection)
    {
        var m = viewProjection;
        var x = new Vector4(m.M11, m.M21, m.M31, m.M41);
        var y = new Vector4(m.M12, m.M22, m.M32, m.M42);
        var z = new Vector4(m.M13, m.M23, m.M33, m.M43);
        var w = new Vector4(m.M14, m.M24, m.M34, m.M44);
        (_left, _right, _bottom, _top, _near, _far) = (w + x, w - x, w + y, w - y, z, w - z);
    }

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
