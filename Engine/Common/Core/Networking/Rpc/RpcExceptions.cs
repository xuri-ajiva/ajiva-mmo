namespace Engine.Common.Core.Networking.Rpc;

public class RpcException : Exception
{
    public RpcException(string message) : base(message) { }
    public RpcException(string message, Exception? inner) : base(message, inner) { }
}

/// <summary>The connection was closed (by either side) or lost before or while sending.</summary>
public sealed class RpcConnectionClosedException : RpcException
{
    public RpcConnectionClosedException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>The system was not negotiated for this connection: one side lacks the proxy or the implementation.</summary>
public sealed class RpcSystemNotAvailableException : RpcException
{
    public RpcSystemNotAvailableException(string message) : base(message) { }
}

/// <summary>The peer sent data that violates the RPC protocol. The connection is closed.</summary>
public sealed class RpcProtocolException : RpcException
{
    public RpcProtocolException(string message, Exception? inner = null) : base(message, inner) { }
}
