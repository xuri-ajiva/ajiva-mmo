namespace Engine.Common.Core.Networking.Rpc;

[AttributeUsage(AttributeTargets.Interface)]
public sealed class RpcSystemAttribute(string name, i32 version) : Attribute
{
    public string Name { get; } = name;
    public i32 Version { get; } = version;

    /// <summary>
    /// Largest payload one call of this system may carry, 1 to <see cref="RpcLimits.MaxPayloadBytesCap"/>; 0 means
    /// <see cref="RpcLimits.DefaultMaxPayloadBytes"/>. Both peers enforce it, so it is part of the contract. A value above
    /// the default needs <see cref="SendBufferBytes"/>, so the larger messages don't count against the shared budget.
    /// </summary>
    public i32 MaxPayloadBytes { get; set; }

    /// <summary>
    /// Outbound bytes this system may queue per connection before the connection is closed with
    /// <see cref="Link.LinkCodes.SendBufferFull"/>. 0 shares the connection's budget
    /// (<see cref="Link.LinkConnection.SendBufferLimit"/>). A system with its own budget doesn't count toward
    /// <see cref="IStreamHandler.SendBufferedBytes"/>, so a bulk transfer doesn't mark the connection congested.
    /// </summary>
    public i64 SendBufferBytes { get; set; }

    /// <summary>
    /// When the side that implements the system runs its handlers. Not part of the wire contract (it doesn't change
    /// the <see cref="RpcSystemId"/>), but of what implementers may do in a handler.
    /// </summary>
    public RpcDispatch Dispatch { get; set; }
}

/// <summary>When a system's incoming calls are dispatched; see <see cref="RpcSystemAttribute.Dispatch"/>.</summary>
public enum RpcDispatch
{
    /// <summary>
    /// With the connection's other systems, as its owner dispatches them: polled from a game server's tick or a
    /// client's frame, or continuously.
    /// </summary>
    Default,

    /// <summary>
    /// As calls arrive, on a network thread, also on a connection that is otherwise polled. Calls of one system on
    /// one connection still run one at a time and in order, so a handler may block that system on that connection;
    /// other systems and connections go on. Handlers must not touch state the tick owns without its lock.
    /// </summary>
    OnArrival,
}
