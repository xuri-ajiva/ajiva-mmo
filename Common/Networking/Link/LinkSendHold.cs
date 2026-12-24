using Interception;

namespace Common.Networking.Link;

/// <summary>
/// Whether a connection's calls wait for <see cref="LinkConnection.SendHeld"/> instead of going out one by one. Shared
/// by the connection's outbound streams.
/// </summary>
[ExcludeFromInterception]
internal sealed class LinkSendHold
{
    private volatile bool _active, _anyWaiting;

    public bool Active
    {
        get => _active;
        set => _active = value;
    }

    /// <summary>A stream has calls that wait.</summary>
    public bool AnyWaiting
    {
        get => _anyWaiting;
        set => _anyWaiting = value;
    }
}
