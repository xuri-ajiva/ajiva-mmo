using Common.Networking.Rpc;
using Common.Rpc;
using Interception;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Common.Networking.Link;

/// <summary>
/// Calls <typeparamref name="TSystem"/> on many peers with one serialization: <see cref="Proxy"/> serializes each call
/// once and the same bytes are queued on every target's stream. Reuse one instance and set <see cref="Targets"/>
/// before each call.
/// </summary>
/// <remarks>
/// Not thread safe; one caller at a time, for example a server's tick. A target that can't take a call (closed, or
/// it didn't negotiate <typeparamref name="TSystem"/>) doesn't stop the others: it is listed in <see cref="Failures"/>
/// until the next call. Each target's own stream still counts, traces and records the call as usual.
/// </remarks>
[ExcludeFromInterception]
public sealed class LinkMulticast<TSystem> where TSystem : IRpcSystem
{
    private readonly List<(IRpcContext Target, RpcException Error)> _failures = [];
    private readonly i32 _maxPayloadBytes = RpcSystemDescriptors.Get<TSystem>().MaxPayloadBytes;

    /// <param name="registry">Must have the proxy for <typeparamref name="TSystem"/> (<c>Add{Name}Proxy()</c>).</param>
    public LinkMulticast(RpcSystemRegistry registry)
    {
        Proxy = registry.CreateProxy<TSystem>(new Fanout(this));
    }

    /// <summary>The peers the next call goes to. A call with no targets still serializes, so skip it instead.</summary>
    public List<IRpcContext> Targets { get; } = [];

    public TSystem Proxy { get; }

    /// <summary>The targets the last call didn't reach, and why.</summary>
    public IReadOnlyList<(IRpcContext Target, RpcException Error)> Failures => _failures;

    private void Write(u16 methodId, scoped ref SerializedMessage message)
    {
        _failures.Clear();
        if (message.Length > (u64)_maxPayloadBytes)
            throw new RpcException($"RPC payload of {message.Length} bytes exceeds the {_maxPayloadBytes} byte limit.");

        foreach (var target in Targets)
        {
            try
            {
                target.StreamHandler.GetStreamFor<TSystem>().WriteMessage(methodId, ref message);
            }
            catch (RpcException e)
            {
                _failures.Add((target, e));
            }
        }
    }

    /// <summary>The proxy's context: every call it makes lands in <see cref="Write"/>.</summary>
    [ExcludeFromInterception]
    private sealed class Fanout(LinkMulticast<TSystem> owner) : IRpcContext, IStreamHandler, IRpcOutbound
    {
        public IStreamHandler StreamHandler => this;
        public ILogger Logger => NullLogger.Instance;

        public T GetProxy<T>() where T : IRpcSystem
            => throw new NotSupportedException("A multicast only sends; it has no proxies of its own.");

        public IRpcOutbound GetStreamFor<T>() where T : IRpcSystem
            => typeof(T) == typeof(TSystem)
                ? this
                : throw new RpcSystemNotAvailableException(
                    $"This multicast sends {typeof(TSystem).Name}, not {typeof(T).Name}.");

        public i64 SendBufferedBytes => 0;

        public void Poll(IRpcContext context) => throw new NotSupportedException("A multicast receives nothing.");

        public void PollContinuously(IRpcContext context) => throw new NotSupportedException("A multicast receives nothing.");

        public void WriteMessage(u16 methodId, scoped ref SerializedMessage message) => owner.Write(methodId, ref message);

        public void WriteMessages(ReadOnlySpan<RpcCall> calls)
            => throw new NotSupportedException("A multicast sends calls made on its proxy.");
    }
}
