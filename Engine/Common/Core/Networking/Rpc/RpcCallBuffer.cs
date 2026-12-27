using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Rpc;
using Engine.Interception;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Engine.Common.Core.Networking.Rpc;

/// <summary>A serialized call; see <see cref="RpcCallBuffer{TSystem}"/>.</summary>
[ExcludeFromInterception]
public readonly record struct RpcCall(u16 MethodId, ReadOnlyMemory<u8> Payload);

/// <summary>
/// Serializes calls to <typeparamref name="TSystem"/> without sending them: each call on <see cref="Proxy"/> becomes
/// <see cref="Last"/>. Any number of connections can then be given it with <see cref="IRpcOutbound.WriteMessages"/>.
/// </summary>
/// <remarks>
/// One thread at a time may call <see cref="Proxy"/>. Calls it made earlier don't move, so other threads can send
/// those meanwhile, until <see cref="Clear"/>.
/// </remarks>
[ExcludeFromInterception]
public sealed class RpcCallBuffer<TSystem> where TSystem : IRpcSystem
{
    private const i32 BlockSize = 256 * 1024;

    private readonly i32 _maxPayloadBytes = RpcSystemDescriptors.Get<TSystem>().MaxPayloadBytes;
    private readonly List<u8[]> _blocks = [];
    private i32 _block;
    private i32 _used;

    /// <param name="registry">Must have the proxy for <typeparamref name="TSystem"/> (<c>Add{Name}Proxy()</c>).</param>
    public RpcCallBuffer(RpcSystemRegistry registry) => Proxy = registry.CreateProxy<TSystem>(new Capture(this));

    public TSystem Proxy { get; }

    /// <summary>The call made last.</summary>
    public RpcCall Last { get; private set; }

    /// <summary>Reuses the memory. Calls taken from this buffer must not be used any more.</summary>
    public void Clear()
    {
        _blocks.RemoveAll(block => block.Length > BlockSize);
        (_block, _used, Last) = (0, 0, default);
    }

    private void Write(u16 methodId, scoped ref SerializedMessage message)
    {
        if (message.Length > (u64)_maxPayloadBytes)
            throw new RpcException($"RPC payload of {message.Length} bytes exceeds the {_maxPayloadBytes} byte limit.");

        var payload = Take((i32)message.Length);
        var rest = payload.Span;
        foreach (var memory in message)
        {
            memory.Span.CopyTo(rest);
            rest = rest[memory.Length..];
        }

        Last = new RpcCall(methodId, payload);
    }

    private Memory<u8> Take(i32 length)
    {
        while (_block < _blocks.Count && _blocks[_block].Length - _used < length) (_block, _used) = (_block + 1, 0);
        if (_block == _blocks.Count) _blocks.Add(GC.AllocateUninitializedArray<u8>(i32.Max(BlockSize, length)));
        var memory = _blocks[_block].AsMemory(_used, length);
        _used += length;
        return memory;
    }

    /// <summary>The proxy's context: every call it makes lands in <see cref="Write"/>.</summary>
    [ExcludeFromInterception]
    private sealed class Capture(RpcCallBuffer<TSystem> owner) : IRpcContext, IStreamHandler, IRpcOutbound
    {
        public IStreamHandler StreamHandler => this;
        public ILogger Logger => NullLogger.Instance;
        public i64 SendBufferedBytes => 0;

        public T GetProxy<T>() where T : IRpcSystem
            => throw new NotSupportedException("A call buffer has no connection.");

        public IRpcOutbound GetStreamFor<T>() where T : IRpcSystem
            => typeof(T) == typeof(TSystem)
                ? this
                : throw new RpcSystemNotAvailableException(
                    $"This buffer is for {typeof(TSystem).Name}, not {typeof(T).Name}.");

        public void Poll(IRpcContext context) => throw new NotSupportedException("A call buffer receives nothing.");

        public void PollContinuously(IRpcContext context)
            => throw new NotSupportedException("A call buffer receives nothing.");

        public void WriteMessage(u16 methodId, scoped ref SerializedMessage message) => owner.Write(methodId, ref message);

        public void WriteMessages(ReadOnlySpan<RpcCall> calls)
            => throw new NotSupportedException("A call buffer only serializes.");
    }
}
