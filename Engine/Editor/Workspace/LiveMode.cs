using Engine.Client.Core.Game;

namespace Engine.Editor.Workspace;

/// <summary>
/// Whether the live world is played or only looked at. Observing, a camera flies on its own while the player stands
/// where it is; playing, one looks through the eyes of the player on foot, and the mouse turns the view. Which it is
/// follows from the camera, so its keys and menu switch it as well. The editor starts observing.
/// </summary>
public sealed class LiveMode
{
    private readonly PlayerCamera _camera;
    private readonly MouseCapture _capture;

    /// <summary>The player flew before, as in a level without a game, and does again when it no longer plays.</summary>
    private bool _flewBefore;

    public LiveMode(PlayerCamera camera, MouseCapture capture)
    {
        _camera = camera;
        _capture = capture;
        _capture.Enabled = false;
        Observe();
    }

    public bool IsPlaying => _camera.Detached == DetachedCamera.None && _camera.Walks;

    /// <summary>Whether the mouse plays too, and not the editor's: <see cref="MouseCapture.ReleaseKey"/> frees it.</summary>
    public bool HasMouse => _capture.Captured;

    public void Observe()
    {
        if (_camera.Detached == DetachedCamera.None) _camera.Detached = DetachedCamera.Free;
        if (_flewBefore) _camera.Walks = false;
        _flewBefore = false;
    }

    /// <summary>A player that a game has put somewhere goes on from there; one that isn't on foot starts at the camera.</summary>
    public void Play()
    {
        if (!_camera.Walks)
        {
            _flewBefore = true;
            _camera.BringPlayer();
            _camera.Walks = true;
        }

        _camera.Detached = DetachedCamera.None;
    }

    /// <summary>Call every frame.</summary>
    /// <param name="isShown">Whether the live world is in the viewport; without it nobody plays.</param>
    public void Update(bool isShown)
    {
        if (!isShown && IsPlaying) Observe();
        _capture.Enabled = IsPlaying;
    }
}
