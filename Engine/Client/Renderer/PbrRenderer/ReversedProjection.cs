using System.Numerics;

namespace Engine.Client.Renderer.PbrRenderer;

public static class ReversedProjection
{
    /// <summary>
    /// A perspective projection with depth reversed: the near plane maps to 1 and the far plane to 0. Floats are most
    /// precise near zero, and perspective already crowds distant depths together, so putting the far plane at zero
    /// keeps far geometry apart. The far plane must stay finite: an infinite far plane would break the normalization
    /// in <see cref="Culling.Frustum.CopyPlanes"/>.
    /// </summary>
    public static Matrix4x4 CreatePerspectiveFieldOfView(f32 fieldOfViewRadians, f32 aspectRatio, f32 nearPlane,
        f32 farPlane)
    {
        var matrix = Matrix4x4.CreatePerspectiveFieldOfView(fieldOfViewRadians, aspectRatio, nearPlane, farPlane);
        matrix.M33 = nearPlane / (farPlane - nearPlane);
        matrix.M43 = nearPlane * farPlane / (farPlane - nearPlane);
        return matrix;
    }
}
