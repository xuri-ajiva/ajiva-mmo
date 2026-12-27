using System.Buffers;
using System.Buffers.Binary;
using Engine.Interception;

namespace Engine.Common.Core.Networking.Rpc;

/// <summary>Per-call flags in the <see cref="MessageHeader"/>. A receiver rejects any bit it doesn't know.</summary>
[Flags]
public enum MessageFlags : u8
{
    None = 0,

    /// <summary>The body starts with an <see cref="RpcTraceContext"/>.</summary>
    TraceContext = 1 << 0,

    /// <summary>Reserved for an extended header. Not defined yet, so it is rejected like any unknown bit.</summary>
    Extended = 1 << 7,
}

/// <summary>
/// Frame header in front of every call: method id (u8), <see cref="MessageFlags"/> (u8) and body length (u32, little
/// endian). The body is the optional field of each set flag, in bit order, then the payload; the length covers both,
/// so a frame can be skipped without understanding its flags.
/// </summary>
[ExcludeFromInterception]
public readonly record struct MessageHeader(u8 MethodId, MessageFlags Flags, u32 BodyLength)
{
    public const i32 Size = 6;

    /// <summary>The flags this version understands.</summary>
    public const MessageFlags KnownFlags = MessageFlags.TraceContext;

    /// <summary>Size of the optional fields that <see cref="Flags"/> announces.</summary>
    public i32 OptionalFieldsSize => (Flags & MessageFlags.TraceContext) != 0 ? RpcTraceContext.Size : 0;

    /// <summary>The body length minus the optional fields.</summary>
    /// <exception cref="RpcProtocolException">A flag this version doesn't know, or a body too short for its fields.</exception>
    public u32 ReadPayloadLength()
    {
        if ((Flags & ~KnownFlags) is var unknown and not MessageFlags.None)
            throw new RpcProtocolException($"Message for method {MethodId} has flags this version doesn't know: {unknown}.");
        if (BodyLength < OptionalFieldsSize)
            throw new RpcProtocolException(
                $"Message for method {MethodId} has a {BodyLength} byte body, too short for its {Flags} fields.");
        return BodyLength - (u32)OptionalFieldsSize;
    }

    public static void Write(IBufferWriter<u8> writer, u8 methodId, MessageFlags flags, u32 bodyLength)
    {
        var span = writer.GetSpan(Size);
        span[0] = methodId;
        span[1] = (u8)flags;
        BinaryPrimitives.WriteUInt32LittleEndian(span[2..], bodyLength);
        writer.Advance(Size);
    }

    public static bool TryRead(in ReadOnlySequence<u8> sequence, out MessageHeader header)
    {
        if (sequence.Length < Size)
        {
            header = default;
            return false;
        }

        Span<u8> buffer = stackalloc u8[Size];
        sequence.Slice(0, Size).CopyTo(buffer);
        header = new MessageHeader(buffer[0], (MessageFlags)buffer[1], BinaryPrimitives.ReadUInt32LittleEndian(buffer[2..]));
        return true;
    }
}
