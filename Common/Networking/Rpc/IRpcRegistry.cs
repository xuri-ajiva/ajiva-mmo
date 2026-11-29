using Common.Networking.AjivaQuic;
using Microsoft.Extensions.Logging;

namespace Common.Networking.Rpc;

/// <summary>Owns the per-system QUIC streams of one connection.</summary>
public interface IStreamHandler
{
    /// <summary>
    /// The outbound stream that carries calls to <typeparamref name="T"/>.
    /// Throws <see cref="RpcConnectionClosedException"/> when the connection is gone and
    /// <see cref="RpcSystemNotAvailableException"/> when the system was not negotiated.
    /// </summary>
    QStream GetStreamFor<T>() where T : IRpcSystem;

    /// <summary>Dispatches all fully received calls on the calling thread.</summary>
    void Poll(IRpcContext context);

    /// <summary>Dispatches calls on background tasks as they arrive, including on streams opened later.</summary>
    void PollContinuously(IRpcContext context);
}

/// <summary>One RPC connection: what implementations receive and what proxies send through.</summary>
public interface IRpcContext
{
    IStreamHandler StreamHandler { get; }
    ILogger Logger { get; }
    T GetProxy<T>() where T : IRpcSystem;
}

/// <summary>
/// Marker for RPC system interfaces. Mark the interface with <see cref="RpcSystemAttribute"/>; the generator
/// produces the descriptor, proxy and registration code for it.
/// </summary>
public interface IRpcSystem;

/// <summary>Generated per RPC system; everything the runtime needs to call or serve it.</summary>
public interface IRpcSystemDescriptor
{
    /// <summary>Name, version and full method signature list. Both sides must agree on it exactly.</summary>
    string SystemHash { get; }

    /// <summary>The <c>[RpcSystem]</c> interface.</summary>
    Type SystemType { get; }

    IRpcSystem CreateProxy(IRpcContext context);

    void Dispatch(IRpcSystem implementation, IRpcContext context, u16 methodId, ReadOnlySpan<u8> payload);

    string DispatchDebug(u16 methodId, ReadOnlySpan<u8> payload);

    string MethodIdToString(u16 methodId);
}

public static class RpcContext
{
    private static readonly AsyncLocal<IRpcContext?> AsyncLocalCurrent = new();

    /// <summary>The connection whose call is currently being dispatched.</summary>
    public static IRpcContext Current => AsyncLocalCurrent.Value ??
                                         throw new InvalidOperationException(
                                             "No IRpcContext is active; RpcContext.Current is only available while an RPC call is being dispatched.");

    public static IRpcContext? CurrentInternal
    {
        get => AsyncLocalCurrent.Value;
        set => AsyncLocalCurrent.Value = value;
    }
}

public static class RpcSystemExtensions
{
    /// <summary>The connection that sent the call currently being handled.</summary>
    public static IRpcContext GetContext(this IRpcSystem system) => RpcContext.Current;

    /// <summary>A proxy back to the connection that sent the call currently being handled.</summary>
    public static T GetProxy<T>(this IRpcSystem system) where T : class, IRpcSystem => RpcContext.Current.GetProxy<T>();
}
