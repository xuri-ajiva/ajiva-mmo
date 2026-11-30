using Common.Networking.AjivaQuic;
using Common.SpacialPartitioning;

namespace ClusterManager.Net;

/// <summary>One peer on the management port. Only touched under <see cref="ClusterServer"/>'s state lock.</summary>
public record ManagementConnectionContext(QServerConnection Connection)
{
    public ServerId? ServerId { get; set; }
    public string? ServerName { get; set; }
    public bool IsReady { get; set; }
    public bool IsObserver { get; set; }
    public i32 ManagementPort { get; set; }
    public i32 GamePort { get; set; }
}
