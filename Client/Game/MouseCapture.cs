using Client.Common;

namespace Client.Game;

/// <summary>
/// Whether the mouse plays or points: captured, it is hidden and turns the view; released, it is the desktop's and the
/// UI's. A client registers it if it captures the mouse at all; the editor doesn't.
/// </summary>
/// <remarks>
/// Released by <see cref="ReleaseKey"/> and when the window loses the focus, captured again by a click into the scene.
/// While it is captured mouse events say so (<see cref="AjivaMouseEvent.Captured"/>).
/// </remarks>
public sealed class MouseCapture
{
    public const AjivaKey ReleaseKey = AjivaKey.Escape;

    private volatile bool _captured = true;

    public bool Captured
    {
        get => _captured;
        set => _captured = value;
    }
}
