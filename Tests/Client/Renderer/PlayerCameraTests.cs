using System.Numerics;
using Engine.Client.Renderer.ClientCommon;
using Engine.Client.Core.Game;
using Engine.Common.Physics;
using Engine.Common.Core.Systems;
using Xunit;

namespace Tests.Client.Renderer;

/// <summary>What the keyboard and mouse do to the player and to a detached camera.</summary>
public sealed class PlayerCameraTests
{
    private const float Dt = 1f / 60;
    private readonly PhysicsWorld _world = new();
    private readonly WalkingPlayer _player = new();
    private readonly PlayerCamera _camera;

    public PlayerCameraTests()
    {
        _world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(50, 1, 50))) { Type = BodyType.Static, Position = new Vector3(0, -1, 0) });
        _camera = new PlayerCamera(_player);
    }

    [Fact]
    public void A_camera_that_circles_a_point_stays_at_its_distance_while_it_turns_and_the_player_only_wants()
    {
        var point = new Vector3(5, 0, 5);
        Tap(PlayerCamera.WalkKey);
        _camera.Circled = point;
        _camera.Distance = 20;
        _camera.LookAlong(0, -45);
        Assert.False(_camera.IsFirstPerson);
        Assert.Equal(point + new Vector3(-1, 1, 0) * (20 / MathF.Sqrt(2)), _camera.View.Position, (a, b) => Vector3.Distance(a, b) < 0.001f);

        // It neither walks nor flies.
        Press(AjivaKey.W);
        Run(0.5f);
        Assert.Equal(20, Vector3.Distance(point, _camera.View.Position), 0.001f);
        Assert.Equal(Vector3.UnitX, _camera.Wanted.Direction, (a, b) => Vector3.Distance(a, b) < 0.001f);
        Tap(PlayerCamera.WalkKey);
        Assert.False(_camera.Walks);

        _camera.Circled = point + new Vector3(3, 0, 0);
        Assert.Equal(20, Vector3.Distance(point + new Vector3(3, 0, 0), _camera.View.Position), 0.001f);

        _camera.Circled = null;
        var before = _camera.View.Position;
        Run(0.5f);
        Assert.True(_camera.IsFirstPerson);
        Assert.True(Vector3.Distance(before, _camera.View.Position) > 1);
    }

    [Fact]
    public void A_player_on_foot_walks_where_its_camera_looks_and_stays_while_another_camera_is_detached()
    {
        Tap(PlayerCamera.WalkKey);
        Run(1);
        var start = _camera.View.Position;
        Assert.Equal(1.65f, start.Y, 0.02f);

        Press(AjivaKey.W);
        Run(1);
        var walked = _camera.View.Position;
        Assert.Equal(new Vector3(0, 0, -4.5f), walked - start, (a, b) => Vector3.Distance(a, b) < 0.2f);
        Tap(AjivaKey.Space);
        Run(0.3f);
        Assert.True(_camera.View.Position.Y > 2.3f, $"Jumped to {_camera.View.Position}");
        Run(1);

        // The key is still down: the player must stop, not walk on alone.
        Tap(PlayerCamera.ObserveKey);
        Run(0.5f);
        var stands = _camera.Views;
        // It takes the player a moment to stop.
        Assert.True(Vector3.Distance(stands.View.Position, stands.Shown.Position) < 0.3f);
        Press(AjivaKey.S);
        Run(1);
        Assert.Equal(stands.View, _camera.Views.View);
        Assert.True(_camera.Views.IsObserved);
        Assert.True(_camera.Views.Shown.Position.Z > stands.View.Position.Z + 5);

        // The other kind takes over, so both sides are the flying one.
        Tap(PlayerCamera.FreeKey);
        Assert.False(_camera.Views.IsObserved);
        Assert.True(_camera.View.Position.Z > stands.View.Position.Z + 5);

        Tap(PlayerCamera.FreeKey);
        Assert.Equal(stands.View, _camera.View);
        Tap(PlayerCamera.WalkKey);
        Assert.False(_player.Exists);
        Assert.Equal(stands.View, _camera.View);
    }

    [Fact]
    public void Keys_do_nothing_while_the_pointer_is_elsewhere_and_a_held_key_switches_once()
    {
        _camera.SetInputEnabled(false);
        Tap(PlayerCamera.WalkKey);
        Assert.False(_camera.Walks);

        _camera.SetInputEnabled(true);
        for (var repeat = 0; repeat < 4; repeat++) Press(PlayerCamera.WalkKey);
        Assert.True(_camera.Walks);
    }

    [Fact]
    public void A_player_can_be_brought_to_the_detached_camera_and_a_detached_one_comes_along_when_a_game_places_the_player()
    {
        _camera.Detached = DetachedCamera.Free;
        Press(AjivaKey.D);
        Run(1);
        var flown = _camera.View;
        Assert.True(flown.Position.X > 5);
        _camera.BringPlayer();
        _camera.Detached = DetachedCamera.None;
        Assert.Equal(flown, _camera.View);

        _camera.Detached = DetachedCamera.Free;
        _camera.StandAt(new Vector3(-20, 0, 7), yaw: 0);
        Assert.Equal(-20, _camera.View.Position.X, 0.01f);
        Assert.Equal(DetachedCamera.Free, _camera.Detached);
        Assert.True(_camera.Walks);
    }

    private void Run(float seconds)
    {
        for (var i = 0; i < seconds / Dt; i++)
        {
            _camera.Update(new UpdateInfo((ulong)i, Dt, i * Dt));
            _player.Step(_world, Dt);
        }

        _camera.Update(new UpdateInfo(0, 0, 0));
    }

    private void Tap(AjivaKey key)
    {
        Press(key);
        Send(key, AjivaKeyboardEventType.KeyUp);
    }

    private void Press(AjivaKey key) => Send(key, AjivaKeyboardEventType.KeyDown);

    private void Send(AjivaKey key, AjivaKeyboardEventType type)
    {
        var data = new AjivaKeyboardEvent(key, AjivaKeyModifiers.None, type);
        var send = new AjivaEvent<AjivaKeyboardEvent>(ref data, false);
        _camera.OnEvent(ref send);
    }
}
