using System.Numerics;
using Engine.Client.Renderer.ClientCommon;
using Engine.Common.Core.Helpers;
using Engine.Common.Core.Systems;

namespace Engine.Client.Renderer.PbrRenderer;

/// <summary>
/// Flies freely: the keyboard moves it, the mouse turns it. Input arrives on the render thread and moving happens on the
/// update thread, so everything here holds <see cref="_lock"/>.
/// </summary>
public class FreeCamera : ICamera, IEventHandler<AjivaMouseEvent>, IEventHandler<AjivaKeyboardEvent>
{
    /// <summary>Vertical, in degrees.</summary>
    public const f32 DefaultFieldOfView = 75;

    /// <summary>What the wheel sets <see cref="MovementSpeed"/> to while the camera turns, in m/s.</summary>
    public const f32 MinMovementSpeed = 0.001f, MaxMovementSpeed = 10_000;

    private const f32 SpeedPerNotch = 1.25f;

    private readonly Lock _lock = new();

    private Vector3 _position = new(0.0f, 0.0f, 3.0f); // Default position
    private f32 _aspectRatio = 16.0f / 9.0f; // Default aspect ratio
    private f32 _fieldOfViewRadians = MathHelper.ToRadians(DefaultFieldOfView);
    private f32 _nearPlane = 0.01f;
    private f32 _farPlane = 100000.0f;

    private f32 _yaw = -MathF.PI / 2.0f; // Initialize looking along -Z
    private f32 _pitch;

    private Vector3 _front = -Vector3.UnitZ;
    private Vector3 _up = Vector3.UnitY;
    private Vector3 _right = Vector3.UnitX;
    private readonly Vector3 _worldUp = Vector3.UnitY;

    private CameraView _view;
    private bool _needsUpdate = true;

    private Vector2 _lastMousePosition = Vector2.Zero;

    public f32 MovementSpeed { get; set; } = 10.0f;
    public f32 SprintMultiplier { get; set; } = 25f;
    public f32 MouseSensitivity { get; set; } = 0.002f;
    public f32 MinPitchRadians { get; set; } = -MathF.PI / 2.0f + 0.01f; // Limit looking straight down
    public f32 MaxPitchRadians { get; set; } = MathF.PI / 2.0f - 0.01f; // Limit looking straight up

    /// <summary>Off, it only turns, and whoever owns it moves it; see <see cref="WantedOnGround"/>.</summary>
    public bool Flies { get; set; } = true;

    private bool _inputEnabled = true;

    private bool _moveForward;
    private bool _moveBackward;
    private bool _moveLeft;
    private bool _moveRight;
    private bool _moveUp;
    private bool _moveDown;
    private bool _sprint;
    private bool _isLooking;
    private bool _hasMouseAnchor;

    public f32 AspectRatio
    {
        set
        {
            using var scope = _lock.EnterScope();
            if (_aspectRatio != value && value > 0)
            {
                _aspectRatio = value;
                _needsUpdate = true;
            }
        }
    }

    public CameraView View
    {
        get
        {
            using var scope = _lock.EnterScope();
            if (_needsUpdate)
            {
                _view = new CameraView(_position, Matrix4x4.CreateLookAt(_position, _position + _front, _up),
                    ReversedProjection.CreatePerspectiveFieldOfView(_fieldOfViewRadians, _aspectRatio, _nearPlane,
                        _farPlane));
                _needsUpdate = false;
            }

            return _view;
        }
    }

    public bool InputEnabled => _inputEnabled;

    public void SetInputEnabled(bool enabled)
    {
        using var scope = _lock.EnterScope();
        if (_inputEnabled == enabled)
        {
            return;
        }

        _inputEnabled = enabled;
        if (!enabled)
        {
            ClearInputState();
        }
    }

    public void Update(UpdateInfo info)
    {
        using var scope = _lock.EnterScope();
        if (Flies && ProcessInput(info.DeltaTime))
        {
            _needsUpdate = true;
        }
    }

    /// <summary>Where the keyboard wants to go along the ground: a unit direction or zero, and whether in a hurry.</summary>
    public (Vector3 Direction, bool Sprint) WantedOnGround
    {
        get
        {
            using var scope = _lock.EnterScope();
            var ahead = new Vector3(MathF.Cos(_yaw), 0, MathF.Sin(_yaw));
            var direction = Vector3.Zero;
            if (_moveForward) direction += ahead;
            if (_moveBackward) direction -= ahead;
            if (_moveLeft) direction -= _right;
            if (_moveRight) direction += _right;
            return (direction.LengthSquared() < 0.01f ? Vector3.Zero : Vector3.Normalize(direction), _sprint);
        }
    }

    /// <summary>Takes over another camera's place, direction and lens.</summary>
    public void LookLike(FreeCamera other)
    {
        Vector3 position;
        f32 yaw, pitch, fieldOfView;
        using (other._lock.EnterScope())
            (position, yaw, pitch, fieldOfView) = (other._position, other._yaw, other._pitch, other._fieldOfViewRadians);
        using var scope = _lock.EnterScope();
        (_position, _yaw, _pitch, _fieldOfViewRadians) = (position, yaw, pitch, fieldOfView);
        UpdateVectors();
    }

    public void SetPosition(Vector3 newPosition)
    {
        using var scope = _lock.EnterScope();
        if (_position != newPosition)
        {
            _position = newPosition;
            _needsUpdate = true;
        }
    }

    public void SetLookDirection(f32 yawDegrees, f32 pitchDegrees)
    {
        using var scope = _lock.EnterScope();
        _yaw = MathHelper.ToRadians(yawDegrees);
        _pitch = Math.Clamp(MathHelper.ToRadians(pitchDegrees), MinPitchRadians, MaxPitchRadians);
        UpdateVectors();
    }

    public void SetFieldOfView(f32 fovDegrees)
    {
        var newFovRad = MathHelper.ToRadians(fovDegrees);
        using var scope = _lock.EnterScope();
        if (_fieldOfViewRadians != newFovRad)
        {
            _fieldOfViewRadians = newFovRad;
            _needsUpdate = true;
        }
    }


    /// <summary>
    /// Recalculates the Front, Right, and Up vectors based on Yaw and Pitch.
    /// </summary>
    private void UpdateVectors()
    {
        // Calculate the new Front vector
        Vector3 front;
        front.X = MathF.Cos(_yaw) * MathF.Cos(_pitch);
        front.Y = MathF.Sin(_pitch);
        front.Z = MathF.Sin(_yaw) * MathF.Cos(_pitch);
        _front = Vector3.Normalize(front);

        // Recalculate the Right and Up vector
        _right = Vector3.Normalize(Vector3.Cross(_front, _worldUp));
        _up = Vector3.Normalize(Vector3.Cross(_right, _front));

        _needsUpdate = true;
    }

    private void ClearInputState()
    {
        _moveForward = false;
        _moveBackward = false;
        _moveLeft = false;
        _moveRight = false;
        _moveUp = false;
        _moveDown = false;
        _sprint = false;

        _isLooking = false;
        _hasMouseAnchor = false;
        _lastMousePosition = Vector2.Zero;
    }

    public void OnEvent(ref AjivaEvent<AjivaKeyboardEvent> inputEvent)
    {
        using var scope = _lock.EnterScope();
        if (!_inputEnabled)
        {
            return;
        }

        var keyDown = inputEvent.EventData.IsPressed == AjivaKeyboardEventType.KeyDown;

        switch (inputEvent.EventData.KeyCode)
        {
            case AjivaKey.W:
                _moveForward = keyDown;
                break;
            case AjivaKey.S:
                _moveBackward = keyDown;
                break;
            case AjivaKey.A:
                _moveLeft = keyDown;
                break;
            case AjivaKey.D:
                _moveRight = keyDown;
                break;
            case AjivaKey.E:
                _moveUp = keyDown;
                break;
            case AjivaKey.Q:
                _moveDown = keyDown;
                break;
            case AjivaKey.LeftShift:
            case AjivaKey.RightShift:
                _sprint = keyDown;
                break;
        }
    }

    private bool ProcessInput(f32 deltaTime)
    {
        var moveDirection = Vector3.Zero;

        if (_moveForward) moveDirection += _front;
        if (_moveBackward) moveDirection -= _front;
        if (_moveLeft) moveDirection -= _right;
        if (_moveRight) moveDirection += _right;
        if (_moveUp) moveDirection += _worldUp;
        if (_moveDown) moveDirection -= _worldUp;

        if (moveDirection == Vector3.Zero)
        {
            return false;
        }

        moveDirection = Vector3.Normalize(moveDirection);
        var currentSpeed = MovementSpeed;
        if (_sprint)
        {
            currentSpeed *= SprintMultiplier;
        }

        _position += moveDirection * currentSpeed * deltaTime;
        return true;
    }

    public void OnEvent(ref AjivaEvent<AjivaMouseEvent> inputEvent)
    {
        using var scope = _lock.EnterScope();
        if (!_inputEnabled)
        {
            return;
        }

        var data = inputEvent.EventData;

        // NOTE:
        // Adjust these property names/enums if your AjivaMouseEvent differs.
        // The pattern is: right button gates look, motion rotates camera.
        switch (data.Type)
        {
            case AjivaMouseEventType.ButtonDown:
                if (data.Button == AjivaMouseButton.Right)
                {
                    _isLooking = true;
                    _hasMouseAnchor = false; // avoid first-frame jump
                }

                break;

            case AjivaMouseEventType.ButtonUp:
                if (data.Button == AjivaMouseButton.Right)
                {
                    _isLooking = false;
                    _hasMouseAnchor = false;
                }

                break;

            case AjivaMouseEventType.Scroll:
                if (_isLooking && Flies)
                {
                    // Browsers count pixels, about a hundred to a notch.
                    var notches = Math.Clamp(data.DeltaY, -1, 1);
                    MovementSpeed = Math.Clamp(MovementSpeed * MathF.Pow(SpeedPerNotch, notches), MinMovementSpeed, MaxMovementSpeed);
                }

                break;

            case AjivaMouseEventType.Move:
                if (!_isLooking && !data.Captured)
                {
                    return;
                }

                Vector2 delta;
                if (data.Captured)
                {
                    delta = new Vector2(data.DeltaX, data.DeltaY);
                    _hasMouseAnchor = false;
                }
                else if (data.DeltaX != 0 || data.DeltaY != 0)
                {
                    delta = new Vector2(data.DeltaX, data.DeltaY);
                    _lastMousePosition = new Vector2(data.X, data.Y);
                    _hasMouseAnchor = true;
                }
                else
                {
                    var current = new Vector2(data.X, data.Y);
                    if (!_hasMouseAnchor)
                    {
                        _lastMousePosition = current;
                        _hasMouseAnchor = true;
                        return;
                    }

                    delta = current - _lastMousePosition;
                    _lastMousePosition = current;
                }

                if (delta.X == 0 && delta.Y == 0)
                {
                    return;
                }

                _yaw += delta.X * MouseSensitivity;
                _pitch -= delta.Y * MouseSensitivity; // invert Y for FPS feel
                _pitch = Math.Clamp(_pitch, MinPitchRadians, MaxPitchRadians);

                UpdateVectors();
                break;
        }
    }
}