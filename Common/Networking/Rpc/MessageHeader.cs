using System.Buffers;
using System.Buffers.Binary;

namespace Common.Networking.Rpc;

/// <summary>Frame header in front of every call: method id (u16) and payload length (u32), little endian.</summary>
public readonly record struct MessageHeader(u16 MethodId, u32 PayloadLength)
{
    public const i32 Size = 6;

    public static void Write(IBufferWriter<u8> writer, u16 methodId, u32 payloadLength)
    {
        var span = writer.GetSpan(Size);
        BinaryPrimitives.WriteUInt16LittleEndian(span, methodId);
        BinaryPrimitives.WriteUInt32LittleEndian(span[2..], payloadLength);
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
        header = new MessageHeader(BinaryPrimitives.ReadUInt16LittleEndian(buffer),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[2..]));
        return true;
    }
}
