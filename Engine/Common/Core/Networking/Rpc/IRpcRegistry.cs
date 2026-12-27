using Engine.Common.Core.Networking.Link;
using Microsoft.Extensions.Logging;

namespace Engine.Common.Core.Networking.Rpc;

/// <summary>Where a proxy's calls to one system go: a Link stream, or a replay's sink.</summary>
public interface IRpcOutbound
{
    void WriteMessage(u16 methodId, scoped ref SerializedMessage message);

    /// <summary>
    /// Queues calls from an <see cref="RpcCallBuffer{TSystem}"/>, all or none. Many small ones are cheaper this way
    /// than one by one. Copies them, so the buffer can be cleared afterwards.
    /// </summary>
    void WriteMessages(ReadOnlySpan<RpcCall> calls);
}

/// <summary>Owns the per-system Link streams of one connection.</summary>
public interface IStreamHandler
{
    /// <summary>
    /// The outbound stream that carries calls to <typeparamref name="T"/>.
    /// Throws <see cref="RpcConnectionClosedException"/> when the connection is gone and
    /// <see cref="RpcSystemNotAvailableException"/> when the system was not negotiated.
    /// </summary>
    IRpcOutbound GetStreamFor<T>() where T : IRpcSystem;

    /// <summary>
    /// Outbound bytes queued on this connection that the transport has not taken yet, in the shared budget only:
    /// systems with their own <see cref="RpcSystemAttribute.SendBufferBytes"/> are not counted.
    /// </summary>
    i64 SendBufferedBytes { get; }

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
    string SystemSignature { get; }

    /// <summary>The signature's fixed-size identity, used in the handshake and in token grants.</summary>
    RpcSystemId SystemId { get; }

    /// <summary>The name given in <c>[RpcSystem]</c>, without version or signatures.</summary>
    string Name { get; }

    /// <summary>Method names in declaration order; method id <c>n</c> is at index <c>n - 1</c>.</summary>
    IReadOnlyList<string> MethodNames { get; }

    /// <summary>The <c>[RpcSystem]</c> interface.</summary>
    Type SystemType { get; }

    /// <summary>Largest payload one call may carry; see <see cref="RpcSystemAttribute.MaxPayloadBytes"/>.</summary>
    i32 MaxPayloadBytes { get; }

    /// <summary>This system's own send budget per connection, or 0 to share the connection's.</summary>
    i64 SendBufferBytes { get; }

    /// <summary>When incoming calls are dispatched; see <see cref="RpcSystemAttribute.Dispatch"/>.</summary>
    RpcDispatch DispatchMode => RpcDispatch.Default;

    IRpcSystem CreateProxy(IRpcContext context);

    void Dispatch(IRpcSystem implementation, IRpcContext context, u16 methodId, ReadOnlySpan<u8> payload);

    string DispatchDebug(u16 methodId, ReadOnlySpan<u8> payload);

    string MethodIdToString(u16 methodId);
}

/// <remarks>
/// Backed by a thread-static, not an AsyncLocal: setting an AsyncLocal allocates a new ExecutionContext on every
/// dispatched call. Dispatch is synchronous, so the context is valid for the synchronous part of a handler only;
/// a handler that awaits must capture it first (or take an <see cref="IRpcContext"/> parameter).
/// </remarks>
public static class RpcContext
{
    [ThreadStatic] private static IRpcContext? _current;

    /// <summary>The connection whose call is currently being dispatched on this thread.</summary>
    public static IRpcContext Current => _current ??
                                         throw new InvalidOperationException(
                                             "No IRpcContext is active; RpcContext.Current is only available synchronously while an RPC call is being dispatched (capture it before awaiting).");

    /// <summary>
    /// <see cref="Current"/> as the connection type the caller expects, e.g. <c>LinkServerConnection</c> in a shared
    /// server-side implementation.
    /// </summary>
    public static T CurrentAs<T>() where T : class, IRpcContext =>
        Current as T ?? throw new InvalidOperationException(
            $"The RPC call being dispatched came from a {Current.GetType().Name}, not a {typeof(T).Name}.");

    public static IRpcContext? CurrentInternal
    {
        get => _current;
        set => _current = value;
    }
}

public static class RpcSystemExtensions
{
    /// <summary>The connection that sent the call currently being handled.</summary>
    public static IRpcContext GetContext(this IRpcSystem system) => RpcContext.Current;

    /// <summary>A proxy back to the connection that sent the call currently being handled.</summary>
    public static T GetProxy<T>(this IRpcSystem system) where T : class, IRpcSystem => RpcContext.Current.GetProxy<T>();

    /// <summary>For peers that may leave at any time, where a call that doesn't reach them is no error.</summary>
    /// <returns>False if the connection is closed or doesn't have the system.</returns>
    public static bool TryCall<TSystem>(this TSystem system, Action<TSystem> call) where TSystem : IRpcSystem
    {
        try
        {
            call(system);
            return true;
        }
        catch (RpcException e) when (e is RpcConnectionClosedException or RpcSystemNotAvailableException)
        {
            return false;
        }
    }
}
