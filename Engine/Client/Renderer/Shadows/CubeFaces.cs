using System.Numerics;

namespace Engine.Client.Renderer.Shadows;

/// <summary>The six views that draw into the faces of a cube map, in the order of its layers: +X, -X, +Y, -Y, +Z, -Z.</summary>
/// <remarks>
/// Cube maps are laid out as seen from outside, so these views are mirrored: triangles that face them wind clockwise.
/// </remarks>
public static class CubeFaces
{
    public const i32 Count = 6;

    private static readonly (Vector3 Forward, Vector3 Right, Vector3 Up)[] Faces =
    [
        (Vector3.UnitX, -Vector3.UnitZ, Vector3.UnitY),
        (-Vector3.UnitX, Vector3.UnitZ, Vector3.UnitY),
        (Vector3.UnitY, Vector3.UnitX, -Vector3.UnitZ),
        (-Vector3.UnitY, Vector3.UnitX, Vector3.UnitZ),
        (Vector3.UnitZ, Vector3.UnitX, Vector3.UnitY),
        (-Vector3.UnitZ, -Vector3.UnitX, Vector3.UnitY),
    ];

    /// <summary>How far a direction is from the nearest one that a face shows, in radians; 0 for those it shows.</summary>
    /// <param name="direction">Of length 1.</param>
    public static f32 AngleTo(i32 face, Vector3 direction)
    {
        var (forward, right, up) = Faces[face];
        var depth = Vector3.Dot(direction, forward);
        if (MathF.Abs(Vector3.Dot(direction, right)) <= depth && MathF.Abs(Vector3.Dot(direction, up)) <= depth) return 0;

        // Seen from the middle of the cube, the face's edges are arcs of great circles.
        ReadOnlySpan<Vector3> corners = [forward + right + up, forward - right + up, forward - right - up, forward + right - up];
        var least = MathF.PI;
        for (var i = 0; i < corners.Length; i++)
        {
            var (from, to) = (corners[i], corners[(i + 1) % corners.Length]);
            var axis = Vector3.Normalize(Vector3.Cross(from, to));
            var along = direction - axis * Vector3.Dot(axis, direction);
            var beside = Vector3.Dot(Vector3.Cross(from, along), axis) >= 0 && Vector3.Dot(Vector3.Cross(along, to), axis) >= 0;
            least = MathF.Min(least, beside
                ? MathF.Asin(MathF.Min(MathF.Abs(Vector3.Dot(axis, direction)), 1))
                : MathF.Acos(Math.Clamp(Vector3.Dot(direction, Vector3.Normalize(from)), -1, 1)));
        }

        return least;
    }

    /// <summary>World to clip space of one face, with depth 1 at the near plane and 0 at the far one.</summary>
    /// <param name="far">Must be larger than <paramref name="near"/>.</param>
    public static Matrix4x4 ViewProjection(i32 face, Vector3 position, f32 near, f32 far)
    {
        var (forward, right, up) = Faces[face];
        var scale = -near / (far - near);
        var depth = forward * scale;
        return new Matrix4x4(
            right.X, up.X, depth.X, forward.X,
            right.Y, up.Y, depth.Y, forward.Y,
            right.Z, up.Z, depth.Z, forward.Z,
            -Vector3.Dot(right, position), -Vector3.Dot(up, position),
            -Vector3.Dot(depth, position) - scale * far, -Vector3.Dot(forward, position));
    }
}
