using Client.Common;

namespace Client.Desktop;

/// <summary>
/// Whether the client's own panels (log, layers, connection, frame times) are around the scene, or the scene has the
/// whole window. A client registers it if they can be hidden; the editor doesn't.
/// </summary>
public sealed class DebugPanels
{
    public const AjivaKey ToggleKey = AjivaKey.F3;

    public bool Shown { get; set; }
}
