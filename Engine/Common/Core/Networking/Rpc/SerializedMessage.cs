using MemoryPack;
using MemoryPack.Internal;
using Engine.Interception;

namespace Engine.Common.Core.Networking.Rpc;

[ExcludeFromInterception]
public ref struct SerializedMessage() : IDisposable
{
    public ReusableLinkedArrayBufferWriter Writer = ReusableLinkedArrayBufferWriterPool.Rent();
    public readonly MemoryPackWriterOptionalState State = MemoryPackWriterOptionalStatePool.Rent(MemoryPackSerializerOptions.Default);

    public void Dispose()
    {
        ReusableLinkedArrayBufferWriterPool.Return(Writer);
        ((IDisposable)State).Dispose();
    }
              
    public ReusableLinkedArrayBufferWriter.Enumerator GetEnumerator()
    {
        return new ReusableLinkedArrayBufferWriter.Enumerator(Writer);
    }
              
    public ulong Length => (ulong)Writer.TotalWritten;
}