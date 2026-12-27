namespace Engine.Common.Core.Config;

public class ClientConfiguration
{
    public bool HeadLess { get; set; } = false;
    /// <summary>Joins the gateway at <see cref="AutoConnectAddress"/>, and every game server it lists.</summary>
    public bool AutoConnect { get; set; } = false;
    public string? AutoConnectAddress { get; set; }
    public string? WindowConfiguration { get; set; }
    public string? ClusterManagerAddress { get; set; }
}
