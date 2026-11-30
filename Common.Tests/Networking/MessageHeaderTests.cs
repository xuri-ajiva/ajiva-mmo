using System.Buffers;
using Common.Networking.Rpc;
using Xunit;

namespace Common.Tests.Networking;

public sealed class MessageHeaderTests
{
    [Fact]
    public void WritesTheLittleEndianWireFormat()
    {
        var writer = new ArrayBufferWriter<u8>();
        MessageHeader.Write(writer, 0x1234, 0x01020304u);

        Assert.Equal(new u8[] { 0x34, 0x12, 0x04, 0x03, 0x02, 0x01 }, writer.WrittenSpan.ToArray());
    }

    [Theory]
    [InlineData((u16)0, 0u)]
    [InlineData((u16)0x1234, 0x01020304u)]
    [InlineData(u16.MaxValue, u32.MaxValue)]
    public void ReadsHeaderAtEverySegmentBoundary(u16 methodId, u32 payloadLength)
    {
        var writer = new ArrayBufferWriter<u8>();
        MessageHeader.Write(writer, methodId, payloadLength);
        Assert.Equal(MessageHeader.Size, writer.WrittenCount);

        for (var split = 1; split < writer.WrittenCount; split++)
        {
            var first = new Segment(writer.WrittenMemory[..split]);
            var last = first.Append(writer.WrittenMemory[split..]);
            var sequence = new ReadOnlySequence<u8>(first, 0, last, last.Memory.Length);

            Assert.True(MessageHeader.TryRead(sequence, out var header), $"Split after byte {split}.");
            Assert.Equal(new MessageHeader(methodId, payloadLength), header);
        }
    }

    [Fact]
    public void RejectsEveryIncompletePrefixAndReadsWithTrailingBytes()
    {
        var writer = new ArrayBufferWriter<u8>();
        MessageHeader.Write(writer, 7, 3);
        writer.Write(new u8[] { 10, 20, 30 });

        for (var length = 0; length < MessageHeader.Size; length++)
            Assert.False(MessageHeader.TryRead(new ReadOnlySequence<u8>(writer.WrittenMemory[..length]), out _));

        Assert.True(MessageHeader.TryRead(new ReadOnlySequence<u8>(writer.WrittenMemory), out var header));
        Assert.Equal(new MessageHeader(7, 3), header);
    }

    private sealed class Segment : ReadOnlySequenceSegment<u8>
    {
        public Segment(ReadOnlyMemory<u8> data) => Memory = data;

        public Segment Append(ReadOnlyMemory<u8> data)
        {
            var next = new Segment(data) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }
}
