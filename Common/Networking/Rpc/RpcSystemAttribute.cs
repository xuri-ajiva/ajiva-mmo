namespace Common.Networking.Rpc;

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
}
