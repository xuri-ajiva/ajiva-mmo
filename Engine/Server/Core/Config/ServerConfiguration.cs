namespace Engine.Server.Core.Config;

/// <summary>What one Server process does. A process can take several roles.</summary>
[Flags]
public enum ServerRoles
{
    /// <summary>A game server worker that registers with the cluster manager.</summary>
    Worker = 1,

    /// <summary>The asset server, configured in the <c>AssetServer</c> section.</summary>
    Assets = 2,
}

public class ServerConfiguration
{
    public ServerRoles Roles { get; set; } = ServerRoles.Worker;

    public string? ClusterManagerAddress { get; set; }

    /// <summary>
    /// The name this worker registers with; it appears in the server map. The app host sets it to the resource name
    /// and finds the worker by it for its health check. Without it, the worker registers under a random name.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// The level whose collision geometry a worker loads from the asset server, the one the cluster manager sends
    /// clients (<see cref="ClusterConfiguration.Level"/>). Without it, or until it has loaded, a flat ground stands in.
    /// </summary>
    public string? Level { get; set; }

    /// <summary>
    /// Most background threads of a worker that send to the players at the end of a tick. More get it done sooner, but
    /// cost more processor time in total. Without it, half the cores, up to 6.
    /// </summary>
    public i32? SendWorkers { get; set; }
}
