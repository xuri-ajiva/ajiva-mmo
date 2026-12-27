using System.Numerics;
using Engine.Editor.Workspace;
using Engine.Client.Core.Game;
using Xunit;

namespace Tests.Editor;

public sealed class LiveModeTests
{
    private readonly MouseCapture _mouse = new();
    private readonly PlayerCamera _camera = new(new WalkingPlayer());
    private readonly LiveMode _live;

    public LiveModeTests() => _live = new LiveMode(_camera, _mouse);

    [Fact]
    public void A_game_puts_the_player_somewhere_and_the_editor_goes_on_observing_from_there()
    {
        _camera.StandAt(new Vector3(30, 0, 40), yaw: 90);
        _live.Update(isShown: true);
        Assert.False(_live.IsPlaying);
        Assert.False(_live.HasMouse);
        Assert.Equal(new Vector2(30, 40), Place(_camera.View.Position));

        _live.Play();
        _live.Update(isShown: true);
        Assert.True(_live.IsPlaying);
        Assert.True(_live.HasMouse);

        // The game's player stays on foot, for everyone else to see.
        _live.Observe();
        _live.Update(isShown: true);
        Assert.True(_camera.Walks);
        Assert.False(_live.HasMouse);
    }

    [Fact]
    public void Without_a_game_the_player_starts_at_the_camera_and_flies_again_afterwards()
    {
        _camera.Detached = DetachedCamera.None;
        _camera.StandAt(new Vector3(5, 0, 6), yaw: 0);
        _camera.Walks = false;
        _camera.Detached = DetachedCamera.Free;

        _live.Play();
        Assert.True(_live.IsPlaying);
        Assert.Equal(new Vector2(5, 6), Place(_camera.View.Position));

        _live.Observe();
        Assert.False(_camera.Walks);
        Assert.Equal(DetachedCamera.Free, _camera.Detached);
    }

    [Fact]
    public void The_mouse_can_be_freed_while_playing_and_nobody_plays_behind_a_document()
    {
        _live.Play();
        _live.Update(isShown: true);
        _mouse.Captured = false;
        _live.Update(isShown: true);
        Assert.True(_live.IsPlaying);
        Assert.False(_live.HasMouse);

        _live.Update(isShown: false);
        Assert.False(_live.IsPlaying);

        // As a click into the scene does.
        _mouse.Captured = true;
        Assert.False(_live.HasMouse);
    }

    private static Vector2 Place(Vector3 position) => new(position.X, position.Z);
}
