namespace Common.Config;

public class ClientConfiguration
{
    public bool HeadLess { get; set; } = false;
    /// <summary>Joins the gateway at <see cref="AutoConnectAddress"/>, and every game server it lists.</summary>
    public bool AutoConnect { get; set; } = false;
    public string? AutoConnectAddress { get; set; }
    public string? WindowConfiguration { get; set; }
    public string? ClusterManagerAddress { get; set; }

    /// <summary>
    /// Compile shaders from their C# sources and reload them on change, as the editor does. Otherwise a client with
    /// an asset server uses its compiled shaders and the ones published there; without one it compiles from source too.
    /// </summary>
    public bool ShadersFromSource { get; set; }
}
