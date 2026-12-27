using System.Numerics;
using Engine.Client.Renderer.ClientCommon;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Common.Physics;
using Engine.Common.Core.Systems;

namespace Engine.Client.Core.Game;

/// <summary>Whether a second camera has been taken off the player, and what it is for.</summary>
public enum DetachedCamera
{
    None,

    /// <summary>It takes over: what is culled, simulated and streamed goes by it. The player stays where it is.</summary>
    Free,

    /// <summary>
    /// It only looks: everything goes on by the player's camera, so one sees from outside what that leaves out.
    /// </summary>
    Observer,
}

/// <summary>
/// The game's camera. The player's own either flies or sits in the head of the <see cref="WalkingPlayer"/>; a second,
/// flying one can be detached from it in two ways (<see cref="DetachedCamera"/>). A game that shows the player from
/// outside has its camera circle a point instead (<see cref="Circled"/>). The keyboard and mouse move the one that is
/// looked through. Keys: <see cref="WalkKey"/>, <see cref="FreeKey"/>, <see cref="ObserveKey"/>.
/// </summary>
public sealed class PlayerCamera(WalkingPlayer player) : ICamera, IEventHandler<AjivaMouseEvent>, IEventHandler<AjivaKeyboardEvent>
{
    public const AjivaKey WalkKey = AjivaKey.G, FreeKey = AjivaKey.F, ObserveKey = AjivaKey.V;

    private const f32 WalkSpeed = 4.5f, RunSpeed = 9;

    /// <summary>From the point it circles, in metres; the mouse wheel changes it.</summary>
    public const f32 MinDistance = 2, MaxDistance = 200;

    private const f32 DistancePerNotch = 1.15f;

    private readonly Lock _lock = new();
    private readonly FreeCamera _own = new(), _detached = new();

    /// <summary>Keys that are down, as holding one repeats its event.</summary>
    private readonly HashSet<AjivaKey> _down = [];

    private DetachedCamera _mode;
    private bool _walks;
    private bool _jump;
    private Vector3? _circled;
    private f32 _distance = 10;
    private bool _inputEnabled = true;

    public f32 AspectRatio
    {
        set
        {
            _own.AspectRatio = value;
            _detached.AspectRatio = value;
        }
    }

    public CameraView View => Views.View;

    public bool IsFirstPerson
    {
        get
        {
            using var scope = _lock.EnterScope();
            return _mode == DetachedCamera.None && _circled is null;
        }
    }

    public CameraViews Views
    {
        get
        {
            using var scope = _lock.EnterScope();
            return _mode switch
            {
                DetachedCamera.Free => new CameraViews(_detached.View),
                DetachedCamera.Observer => new CameraViews(_own.View, _detached.View),
                _ => new CameraViews(_own.View),
            };
        }
    }

    public WalkingPlayer Player => player;

    /// <summary>
    /// What the player's camera circles, turned by the mouse, or null for a camera of its own. The game moves the point
    /// along on every frame, and the player by itself, such as by <see cref="Wanted"/>.
    /// </summary>
    public Vector3? Circled
    {
        get
        {
            using var scope = _lock.EnterScope();
            return _circled;
        }
        set
        {
            using var scope = _lock.EnterScope();
            _circled = value;
            if (value is null)
            {
                _own.Flies = !_walks;
                return;
            }

            if (_walks) player.Stop();
            (_walks, _own.Flies) = (false, false);
            PlaceOnCircle();
        }
    }

    /// <summary>From <see cref="Circled"/>, in metres.</summary>
    public f32 Distance
    {
        get
        {
            using var scope = _lock.EnterScope();
            return _distance;
        }
        set
        {
            using var scope = _lock.EnterScope();
            _distance = Math.Clamp(value, MinDistance, MaxDistance);
            PlaceOnCircle();
        }
    }

    /// <summary>Turns the player's camera, in degrees: a yaw of 0 is +X, 90 is +Z.</summary>
    public void LookAlong(f32 yaw, f32 pitch)
    {
        using var scope = _lock.EnterScope();
        _own.SetLookDirection(yaw, pitch);
        PlaceOnCircle();
    }

    /// <summary>Where the keyboard wants the player to go, by the way its camera looks: a unit direction or zero, and whether in a hurry.</summary>
    public (Vector3 Direction, bool Sprint) Wanted => _own.WantedOnGround;

    private void PlaceOnCircle()
    {
        if (_circled is { } point) _own.SetPosition(point - _own.View.Rays.Forward * _distance);
    }

    /// <summary>Whether something steps the player, without which one on foot would be stuck.</summary>
    public bool CanWalk
    {
        get;
        set
        {
            using var scope = _lock.EnterScope();
            field = value;
            if (!value) Walks = false;
        }
    } = true;

    /// <summary>Whether the player is on foot. Turning it on puts it where its camera is.</summary>
    public bool Walks
    {
        get
        {
            using var scope = _lock.EnterScope();
            return _walks;
        }
        set
        {
            using var scope = _lock.EnterScope();
            if (_walks == value || (value && (!CanWalk || _circled is not null))) return;
            _walks = value;
            _own.Flies = !value;
            if (value) player.Start(_own.View.Position);
            else player.Stop();
        }
    }

    /// <summary>
    /// Puts the player somewhere on foot, such as where a game starts, looking along <paramref name="yaw"/> (0 is +X, 90 is +Z).
    /// A detached camera comes along.
    /// </summary>
    public void StandAt(Vector3 feet, f32 yaw)
    {
        using var scope = _lock.EnterScope();
        _own.SetPosition(feet + new Vector3(0, new CharacterSettings().EyeHeight, 0));
        _own.SetLookDirection(yaw, 0);
        if (_mode != DetachedCamera.None) _detached.LookLike(_own);
        if (!CanWalk) return;
        (_walks, _own.Flies) = (true, false);
        player.Start(_own.View.Position);
    }

    /// <summary>Puts the player where the detached camera is, looking the same way.</summary>
    public void BringPlayer()
    {
        using var scope = _lock.EnterScope();
        if (_mode == DetachedCamera.None) return;
        _own.LookLike(_detached);
        if (_walks) player.Start(_own.View.Position);
    }

    /// <summary>A camera that is detached starts where the player's is.</summary>
    public DetachedCamera Detached
    {
        get
        {
            using var scope = _lock.EnterScope();
            return _mode;
        }
        set
        {
            using var scope = _lock.EnterScope();
            if (_mode == value) return;
            if (_mode == DetachedCamera.None)
            {
                _detached.LookLike(_own);
                _detached.MovementSpeed = _own.MovementSpeed;
            }

            _mode = value;
            // Whoever loses the keyboard must not go on walking.
            _own.SetInputEnabled(false);
            _detached.SetInputEnabled(false);
            Controlled.SetInputEnabled(_inputEnabled);
        }
    }

    /// <summary>How fast the camera that has the keyboard flies, in m/s.</summary>
    public f32 FlyingSpeed
    {
        get
        {
            using var scope = _lock.EnterScope();
            return Controlled.MovementSpeed;
        }
        set
        {
            using var scope = _lock.EnterScope();
            Controlled.MovementSpeed = value;
        }
    }

    /// <summary>Where the camera that has the keyboard is.</summary>
    public Vector3 ControlledPosition
    {
        get
        {
            using var scope = _lock.EnterScope();
            return Controlled.View.Position;
        }
    }

    private FreeCamera Controlled => _mode == DetachedCamera.None ? _own : _detached;

    public void SetInputEnabled(bool enabled)
    {
        using var scope = _lock.EnterScope();
        _inputEnabled = enabled;
        if (!enabled) _down.Clear();
        Controlled.SetInputEnabled(enabled);
    }

    public void Update(UpdateInfo info)
    {
        using var scope = _lock.EnterScope();
        if (_mode != DetachedCamera.None) _detached.Update(info);
        if (_circled is not null) return;
        if (!_walks)
        {
            _own.Update(info);
            return;
        }

        var (direction, sprint) = _own.WantedOnGround;
        player.Want(direction * (sprint ? RunSpeed : WalkSpeed), _jump);
        _jump = false;
        if (player.Eye is { } eye) _own.SetPosition(eye);
    }

    public void OnEvent(ref AjivaEvent<AjivaMouseEvent> inputEvent)
    {
        using var scope = _lock.EnterScope();
        Controlled.OnEvent(ref inputEvent);
        if (_circled is null || _mode != DetachedCamera.None || !_inputEnabled) return;
        if (inputEvent.EventData.Type == AjivaMouseEventType.Scroll)
            _distance = Math.Clamp(_distance * MathF.Pow(DistancePerNotch, -Math.Clamp(inputEvent.EventData.DeltaY, -1, 1)), MinDistance, MaxDistance);
        PlaceOnCircle();
    }

    public void OnEvent(ref AjivaEvent<AjivaKeyboardEvent> inputEvent)
    {
        using var scope = _lock.EnterScope();
        if (!_inputEnabled) return;
        var key = inputEvent.EventData.KeyCode;
        if (inputEvent.EventData.IsPressed != AjivaKeyboardEventType.KeyDown)
        {
            _down.Remove(key);
        }
        else if (_down.Add(key) && (inputEvent.EventData.Modifiers & (AjivaKeyModifiers.Control | AjivaKeyModifiers.Alt)) == 0)
        {
            switch (key)
            {
                case WalkKey:
                    Walks = !Walks;
                    return;
                case FreeKey:
                    Detached = Detached == DetachedCamera.Free ? DetachedCamera.None : DetachedCamera.Free;
                    return;
                case ObserveKey:
                    Detached = Detached == DetachedCamera.Observer ? DetachedCamera.None : DetachedCamera.Observer;
                    return;
                case AjivaKey.Space when _walks && _mode == DetachedCamera.None:
                    _jump = true;
                    return;
            }
        }

        Controlled.OnEvent(ref inputEvent);
    }
}
