using Engine.Client.Renderer.ClientCommon;

namespace Engine.Client.Core.Game;

/// <summary>
/// Whether the mouse plays or points: captured, it is hidden and turns the view; released, it is the desktop's and the
/// UI's. A client registers it if it captures the mouse at all.
/// </summary>
/// <remarks>
/// Released by <see cref="ReleaseKey"/> and when the window loses the focus, captured again by a click into the scene.
/// While it is captured mouse events say so (<see cref="AjivaMouseEvent.Captured"/>).
/// </remarks>
public sealed class MouseCapture
{
    public const AjivaKey ReleaseKey = AjivaKey.Escape;

    private volatile bool _captured = true;
    private volatile bool _enabled = true;

    public bool Captured
    {
        get => _captured;
        set => _captured = value && _enabled;
    }

    /// <summary>Whether the mouse can play at all, unlike in an editor that only looks. Turning it on captures the mouse.</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            _captured = value;
        }
    }
}
