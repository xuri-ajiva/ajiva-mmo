using System.ComponentModel;
using System.Runtime.InteropServices;
using Engine.Interception;
using MemoryPack;

namespace Engine.Common.Core.Networking.Rpc;

/// <summary>Used by generated dispatch code to read parameters without copying them out of the payload.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[ExcludeFromInterception]
public static class RpcPayload
{
    /// <summary>
    /// A <c>ReadOnlySpan&lt;T&gt;</c> parameter as a view into the received payload. It is only valid while the
    /// handler runs (dispatch is synchronous); a handler that keeps the data must copy it. Same wire format as
    /// <c>WriteSpan</c>/<c>ReadArray</c>.
    /// </summary>
    public static ReadOnlySpan<T> UnmanagedView<T>(ref MemoryPackReader reader) where T : unmanaged
    {
        reader.DangerousReadUnmanagedSpanView<T>(out var isNull, out var view);
        // The payload has no alignment guarantee; T is read with unaligned loads, which x64 and ARM64 allow.
        return isNull ? default : MemoryMarshal.Cast<u8, T>(view);
    }

    /// <summary>
    /// A <c>Span&lt;T&gt;</c> parameter: the same view as <see cref="UnmanagedView{T}"/>. The received message is
    /// thrown away after the call, so writes change nothing anyone sees (the generator warns, RPC016).
    /// </summary>
    public static Span<T> UnmanagedWritableView<T>(ref MemoryPackReader reader) where T : unmanaged
    {
        var view = UnmanagedView<T>(ref reader);
        // Sound: the payload is a private receive buffer (pipe segment or pooled array) that nothing reads after
        // dispatch returns, and the span can't outlive the call.
        return MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(view), view.Length);
    }
}
