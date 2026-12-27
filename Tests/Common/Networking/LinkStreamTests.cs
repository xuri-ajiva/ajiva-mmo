using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Rpc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tests.Common.Networking;

public sealed class LinkStreamTests
{
    private const i32 MessageBytes = 1024 * 1024;
    private const i32 Messages = 8;
    private const i32 PauseAfter = 4 * 1024 * 1024;

    /// <summary>
    /// A peer that grants credit for what it received must not make the sender overflow: what the transport took no
    /// longer counts as buffered, even while the rest of the same backlog is still being written.
    /// </summary>
    [Fact]
    public async Task Bytes_the_transport_took_leave_the_send_buffer_before_the_backlog_is_done()
    {
        using var deadline = LinkTestPeer.TestDeadline();
        var transport = new PausingStream();
        var buffer = new LinkSendBuffer(i64.MaxValue);
        await using var stream = new LinkStream(new TransportStream(transport), NullLogger.Instance, (_, _) => { },
            deadline.Token, buffer);
        for (var i = 0; i < Messages; i++) Write(stream);
        var queued = buffer.Buffered;

        transport.Started.SetResult();
        await transport.Paused.Task.WaitAsync(deadline.Token);

        Assert.InRange(buffer.Buffered, queued - transport.Taken, queued - transport.Taken + 512 * 1024);

        transport.Resumed.SetResult();
        stream.CompleteWrites();
        await stream.Completion.WaitAsync(deadline.Token);
        Assert.Equal(queued, transport.Taken);
        Assert.Equal(0, buffer.Buffered);
        Assert.True(transport.Completed);
    }

    private static void Write(LinkStream stream)
    {
        var message = new SerializedMessage();
        try
        {
            message.Writer.GetSpan(MessageBytes)[..MessageBytes].Clear();
            message.Writer.Advance(MessageBytes);
            stream.WriteMessage(1, ref message);
        }
        finally
        {
            message.Dispose();
        }
    }

    private sealed class TransportStream(PausingStream stream) : LinkTransportStream(stream, 1)
    {
        public override void CompleteWrites() => stream.Completed = true;
    }

    /// <summary>Takes nothing until <see cref="Started"/>, then pauses once it has <see cref="PauseAfter"/> bytes.</summary>
    private sealed class PausingStream : Stream
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public i64 Taken;
        public bool Completed;

        public override async ValueTask WriteAsync(ReadOnlyMemory<u8> buffer, CancellationToken cancellationToken = default)
        {
            await Started.Task;
            if (Taken >= PauseAfter)
            {
                Paused.TrySetResult();
                await Resumed.Task;
            }

            Taken += buffer.Length;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override i64 Length => throw new NotSupportedException();
        public override i64 Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override i32 Read(u8[] buffer, i32 offset, i32 count) => throw new NotSupportedException();
        public override i64 Seek(i64 offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(i64 value) => throw new NotSupportedException();
        public override void Write(u8[] buffer, i32 offset, i32 count) => throw new NotSupportedException();
    }
}
