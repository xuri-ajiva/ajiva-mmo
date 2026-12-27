using System.ComponentModel;
using MemoryPack;

namespace Engine.Common.Core.Networking.Rpc;

/// <summary>
/// Warms up MemoryPack formatters on a single thread during module initialization. MemoryPack 1.22.0 marks a type
/// registered before storing its formatter, so concurrent first-time use across threads can observe a null formatter
/// and throw <see cref="NullReferenceException"/>.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class RpcMemoryPackWarmup
{
    public static void Register<T>()
    {
        if (MemoryPackFormatterProvider.IsRegistered<T>())
            return;

        using var state = MemoryPackReaderOptionalStatePool.Rent(MemoryPackSerializerOptions.Default);
        var reader = new MemoryPackReader(ReadOnlySpan<u8>.Empty, state);
        try
        {
            _ = reader.GetFormatter<T>();
        }
        finally
        {
            reader.Dispose();
        }
    }
}
