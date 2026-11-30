namespace Server.Common.Config;

public class ServerConfiguration
{
    public string? ClusterManagerAddress { get; set; }

    /// <summary>
    /// The name this worker registers with; it appears in the server map. The app host sets it to the resource name
    /// and finds the worker by it for its health check. Without it, the worker registers under a random name.
    /// </summary>
    public string? Name { get; set; }
}
