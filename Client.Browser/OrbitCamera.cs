using System.Numerics;
using Client.Renderer.PbrRenderer;
using Common.Systems;

namespace Client.Browser;

/// <summary>
/// Orbits a movable target. Dragging turns, the wheel zooms, and WASD/QE moves the target across the world so
/// game servers stream chunks around the camera.
/// </summary>
internal sealed class OrbitCamera : ICamera
{
    private const f32 DragRadiansPerPixel = 0.005f;
    private const f32 IdleRadiansPerSecond = 0.15f;
    private const f32 MoveUnitsPerSecond = 20f;
    private const f32 MinPitch = -1.4f;
    private const f32 MaxPitch = 1.4f;

    private Vector3 _target = new(4, 0, 4);
    private f32 _yaw = 0.8f;
    private f32 _pitch = -0.45f;
    private f32 _distance = 18f;
    private bool _userInteracted;

    public Vector3 Position { get; private set; }
    public f32 AspectRatio { get; set; } = 16f / 9f;
    public Matrix4x4 ViewMatrix { get; private set; }

    public Matrix4x4 ProjectionMatrix =>
        Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3, AspectRatio, 0.1f, 500f);

    public Matrix4x4 ViewProjectionMatrix => ViewMatrix * ProjectionMatrix;

    public void Attach() => UpdateView();

    public void Update(UpdateInfo info)
    {
        var dragX = (f32)PageInterop.TakePointerDeltaX();
        var dragY = (f32)PageInterop.TakePointerDeltaY();
        var wheel = (f32)PageInterop.TakeWheelDelta();
        var moveForward = (f32)PageInterop.GetMoveForward();
        var moveRight = (f32)PageInterop.GetMoveRight();
        var moveUp = (f32)PageInterop.GetMoveUp();

        if (dragX != 0 || dragY != 0 || wheel != 0 || moveForward != 0 || moveRight != 0 || moveUp != 0)
            _userInteracted = true;

        if (!_userInteracted)
            _yaw += IdleRadiansPerSecond * info.DeltaTime;

        _yaw -= dragX * DragRadiansPerPixel;
        _pitch = Math.Clamp(_pitch - dragY * DragRadiansPerPixel, MinPitch, MaxPitch);
        _distance = Math.Clamp(_distance * MathF.Exp(wheel * 0.001f), 3f, 250f);

        if (moveForward != 0 || moveRight != 0 || moveUp != 0)
        {
            var forward = Vector3.Normalize(new Vector3(-MathF.Cos(_yaw), 0, -MathF.Sin(_yaw)));
            var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
            var delta = (forward * moveForward + right * moveRight + Vector3.UnitY * moveUp)
                        * (MoveUnitsPerSecond * info.DeltaTime);
            _target += delta;
        }

        UpdateView();
    }

    private void UpdateView()
    {
        var offset = new Vector3(
            MathF.Cos(_pitch) * MathF.Cos(_yaw),
            -MathF.Sin(_pitch),
            MathF.Cos(_pitch) * MathF.Sin(_yaw)) * _distance;
        Position = _target + offset;
        ViewMatrix = Matrix4x4.CreateLookAt(Position, _target, Vector3.UnitY);
    }
}
