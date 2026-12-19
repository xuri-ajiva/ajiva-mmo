using System.Numerics;

namespace Client.Renderer.PbrRenderer;

/// <summary>
/// Where a camera stands and what it sees at one moment. Whatever belongs together, like a frame, must use one of these
/// throughout: the camera turns and moves on other threads meanwhile.
/// </summary>
public readonly record struct CameraView(Vector3 Position, Matrix4x4 ViewMatrix, Matrix4x4 ProjectionMatrix)
{
    public Matrix4x4 ViewProjectionMatrix { get; } = ViewMatrix * ProjectionMatrix;
}
