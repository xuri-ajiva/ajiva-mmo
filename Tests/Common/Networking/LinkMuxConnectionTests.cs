using System.IO.Pipelines;
using System.Net;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Mux;
using Xunit;

namespace Tests.Common.Networking;

public class LinkMuxConnectionTests
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

    [Fact(Timeout = 10_000)]
    public async Task Data_arrives_in_order_and_the_end_of_a_stream_is_seen()
    {
        var token = TestContext.Current.CancellationToken;
        var (client, server) = CreatePair();
        await using var _ = client;
        await using var __ = server;

        var outbound = await client.OpenOutboundStreamAsync(token);
        await outbound.Stream.WriteAsync("hello "u8.ToArray(), token);
        await outbound.Stream.WriteAsync("world"u8.ToArray(), token);
        outbound.CompleteWrites();

        var inbound = await server.AcceptInboundStreamAsync(token);
        Assert.Equal("hello world", await ReadToEndAsync(inbound.Stream, token));
    }

    [Fact(Timeout = 10_000)]
    public async Task A_large_write_does_not_hold_up_another_stream()
    {
        var token = TestContext.Current.CancellationToken;
        var (client, server) = CreatePair();
        await using var _ = client;
        await using var __ = server;

        var bulk = await client.OpenOutboundStreamAsync(token);
        var small = await client.OpenOutboundStreamAsync(token);
        var bulkWrite = bulk.Stream.WriteAsync(new u8[4 * 1024 * 1024], token).AsTask();
        await small.Stream.WriteAsync("ping"u8.ToArray(), token);

        // The small write completes while the 4 MB one is still being interleaved chunk by chunk.
        Assert.False(bulkWrite.IsCompleted);

        var first = await server.AcceptInboundStreamAsync(token);
        var second = await server.AcceptInboundStreamAsync(token);
        var smallInbound = first.Id == small.Id ? first : second;
        var bulkInbound = first.Id == small.Id ? second : first;
        var buffer = new u8[4];
        await smallInbound.Stream.ReadExactlyAsync(buffer, token);
        Assert.Equal("ping"u8.ToArray(), buffer);

        var drain = bulkInbound.Stream.CopyToAsync(Stream.Null, token);
        await bulkWrite;
        bulk.CompleteWrites();
        await drain;
    }

    [Fact(Timeout = 10_000)]
    public async Task Close_tells_the_peer_the_code()
    {
        var token = TestContext.Current.CancellationToken;
        var (client, server) = CreatePair();
        await using var _ = client;
        await using var __ = server;

        var accept = server.AcceptInboundStreamAsync(token).AsTask();
        await client.CloseAsync(LinkCodes.Kicked, token);
        await client.DisposeAsync();

        var error = await Assert.ThrowsAsync<LinkTransportClosedException>(() => accept);
        Assert.Equal(new LinkDisconnectInfo(LinkDisconnectReason.RemoteClose, LinkCodes.Kicked), error.Info);
    }

    [Fact(Timeout = 10_000)]
    public async Task A_silent_peer_times_out()
    {
        var token = TestContext.Current.CancellationToken;
        var (ours, peer) = DuplexPipe.CreatePair();
        await using var theirs = peer;
        Task? drain = null;
        try
        {
            await using var connection = new LinkMuxConnection(ours, isClient: true, TimeSpan.FromMilliseconds(300));
            drain = theirs.Stream.CopyToAsync(Stream.Null, token);
            var error = await Assert.ThrowsAsync<LinkTransportClosedException>(
                async () => await connection.AcceptInboundStreamAsync(token));
            Assert.Equal(LinkDisconnectReason.Timeout, error.Info.Reason);
        }
        finally
        {
            if (drain is not null)
                await drain.WaitAsync(token);
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task Disposing_a_stream_ends_a_read_that_is_waiting()
    {
        var token = TestContext.Current.CancellationToken;
        var (client, server) = CreatePair();
        await using var _ = client;
        await using var __ = server;

        var outbound = await client.OpenOutboundStreamAsync(token);
        await outbound.Stream.WriteAsync("x"u8.ToArray(), token);
        var inbound = await server.AcceptInboundStreamAsync(token);
        var buffer = new u8[1];
        await inbound.Stream.ReadExactlyAsync(buffer, token);

        var read = inbound.Stream.ReadExactlyAsync(buffer, token).AsTask();
        Assert.False(read.IsCompleted);
        await inbound.DisposeAsync();

        // The peer keeps the stream open: only the dispose can end this read.
        await Assert.ThrowsAsync<ObjectDisposedException>(() => read.WaitAsync(token));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await inbound.Stream.ReadExactlyAsync(buffer, token));
    }

    internal static (LinkMuxConnection Client, LinkMuxConnection Server) CreatePair()
    {
        var (a, b) = DuplexPipe.CreatePair();
        return (new LinkMuxConnection(a, isClient: true, IdleTimeout), new LinkMuxConnection(b, isClient: false, IdleTimeout));
    }

    private static async Task<string> ReadToEndAsync(Stream stream, CancellationToken token)
    {
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(token);
    }

    /// <summary>Two in-memory byte streams wired back to back, standing in for a TCP connection.</summary>
    internal sealed class DuplexPipe(PipeReader input, PipeWriter output) : LinkDuplexStream
    {
        private readonly Stream _stream = new DuplexStream(input.AsStream(), output.AsStream());

        public static (DuplexPipe, DuplexPipe) CreatePair()
        {
            var toB = new Pipe();
            var toA = new Pipe();
            return (new DuplexPipe(toA.Reader, toB.Writer), new DuplexPipe(toB.Reader, toA.Writer));
        }

        public override Stream Stream => _stream;
        public override IPEndPoint? LocalEndPoint => null;
        public override IPEndPoint? RemoteEndPoint => null;

        public override async ValueTask ShutdownSendAsync() => await output.CompleteAsync();

        /// <summary>Like closing a socket: the peer sees end of stream and our pending read is aborted.</summary>
        public override async ValueTask DisposeAsync()
        {
            await output.CompleteAsync();
            input.CancelPendingRead();
        }
    }

    private sealed class DuplexStream(Stream input, Stream output) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;

        public override ValueTask<i32> ReadAsync(Memory<u8> buffer, CancellationToken token = default)
            => input.ReadAsync(buffer, token);

        public override ValueTask WriteAsync(ReadOnlyMemory<u8> buffer, CancellationToken token = default)
            => output.WriteAsync(buffer, token);

        public override Task FlushAsync(CancellationToken token) => output.FlushAsync(token);
        public override void Flush() => output.Flush();
        public override i32 Read(u8[] buffer, i32 offset, i32 count) => input.Read(buffer, offset, count);
        public override void Write(u8[] buffer, i32 offset, i32 count) => output.Write(buffer, offset, count);
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
