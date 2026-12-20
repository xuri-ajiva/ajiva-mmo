using System.Numerics;

namespace Client.Renderer.PbrRenderer;

/// <summary>
/// Where a camera stands and what it sees at one moment. Whatever belongs together, like a frame, must use one of these
/// throughout: the camera turns and moves on other threads meanwhile.
/// </summary>
public readonly record struct CameraView(Vector3 Position, Matrix4x4 ViewMatrix, Matrix4x4 ProjectionMatrix)
{
    public Matrix4x4 ViewProjectionMatrix { get; } = ViewMatrix * ProjectionMatrix;

    /// <summary>
    /// The view direction at the middle of the screen, and what going to its right and top edge adds to it. Multiplied
    /// with a view depth, their sum leads from the camera to the point there.
    /// </summary>
    public (Vector3 Forward, Vector3 Right, Vector3 Up) Rays =>
        // System.Numerics keeps the camera's axes in the columns of the view matrix, and the x and y scale of a
        // perspective projection in M11 and M22.
        (new Vector3(-ViewMatrix.M13, -ViewMatrix.M23, -ViewMatrix.M33),
            new Vector3(ViewMatrix.M11, ViewMatrix.M21, ViewMatrix.M31) / ProjectionMatrix.M11,
            new Vector3(ViewMatrix.M12, ViewMatrix.M22, ViewMatrix.M32) / ProjectionMatrix.M22);
}
