using System.Numerics;

namespace Client.Renderer.Shadows;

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
