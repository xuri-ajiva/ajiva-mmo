using System.Buffers;
using System.Diagnostics;
using Engine.Common.Core.Networking.Rpc;
using Xunit;

namespace Tests.Common.Networking;

public sealed class MessageHeaderTests
{
    [Fact]
    public void WritesMethodFlagsAndLittleEndianLength()
    {
        var writer = new ArrayBufferWriter<u8>();
        MessageHeader.Write(writer, 0x12, MessageFlags.TraceContext, 0x01020304u);

        Assert.Equal(new u8[] { 0x12, 0x01, 0x04, 0x03, 0x02, 0x01 }, writer.WrittenSpan.ToArray());
    }

    [Theory]
    [InlineData((u8)0, MessageFlags.None, 0u)]
    [InlineData((u8)0x12, MessageFlags.TraceContext, 0x01020304u)]
    [InlineData(u8.MaxValue, MessageFlags.Extended, u32.MaxValue)]
    public void ReadsHeaderAtEverySegmentBoundary(u8 methodId, MessageFlags flags, u32 bodyLength)
    {
        var writer = new ArrayBufferWriter<u8>();
        MessageHeader.Write(writer, methodId, flags, bodyLength);
        Assert.Equal(MessageHeader.Size, writer.WrittenCount);

        for (var split = 1; split < writer.WrittenCount; split++)
        {
            var first = new Segment(writer.WrittenMemory[..split]);
            var last = first.Append(writer.WrittenMemory[split..]);
            var sequence = new ReadOnlySequence<u8>(first, 0, last, last.Memory.Length);

            Assert.True(MessageHeader.TryRead(sequence, out var header), $"Split after byte {split}.");
            Assert.Equal(new MessageHeader(methodId, flags, bodyLength), header);
        }
    }

    [Fact]
    public void RejectsEveryIncompletePrefixAndReadsWithTrailingBytes()
    {
        var writer = new ArrayBufferWriter<u8>();
        MessageHeader.Write(writer, 7, MessageFlags.None, 3);
        writer.Write(new u8[] { 10, 20, 30 });

        for (var length = 0; length < MessageHeader.Size; length++)
            Assert.False(MessageHeader.TryRead(new ReadOnlySequence<u8>(writer.WrittenMemory[..length]), out _));

        Assert.True(MessageHeader.TryRead(new ReadOnlySequence<u8>(writer.WrittenMemory), out var header));
        Assert.Equal(new MessageHeader(7, MessageFlags.None, 3), header);
    }

    [Fact]
    public void ThePayloadIsTheBodyWithoutTheAnnouncedFields()
    {
        Assert.Equal(10u, new MessageHeader(1, MessageFlags.None, 10).ReadPayloadLength());
        Assert.Equal(10u, new MessageHeader(1, MessageFlags.TraceContext, RpcTraceContext.Size + 10).ReadPayloadLength());
    }

    [Theory]
    [InlineData(MessageFlags.Extended)]
    [InlineData((MessageFlags)(1 << 3))]
    [InlineData(MessageFlags.TraceContext | (MessageFlags)(1 << 6))]
    public void FlagsThisVersionDoesNotKnowAreAProtocolError(MessageFlags flags)
        => Assert.Throws<RpcProtocolException>(() => new MessageHeader(1, flags, 100).ReadPayloadLength());

    [Fact]
    public void ABodyShorterThanItsFieldsIsAProtocolError()
        => Assert.Throws<RpcProtocolException>(
            () => new MessageHeader(1, MessageFlags.TraceContext, RpcTraceContext.Size - 1).ReadPayloadLength());

    [Fact]
    public void TheTraceContextRoundTrips()
    {
        var context = new RpcTraceContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom());
        var bytes = new u8[RpcTraceContext.Size];
        context.Write(bytes);
        Assert.Equal(context, RpcTraceContext.Read(bytes));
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
