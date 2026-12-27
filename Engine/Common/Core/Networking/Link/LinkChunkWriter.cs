using Engine.Common.Core.Networking.Link.Mux;
using Engine.Interception;

namespace Engine.Common.Core.Networking.Link;

/// <summary>Writes framed calls into a <see cref="LinkChunkQueue"/> while holding the lock that guards it.</summary>
/// <param name="channel">
/// The multiplexed stream they belong to, whose frame headers go in between; 0 if the transport has streams of its own.
/// </param>
/// <param name="scope">Left with the writer; nothing if the caller holds the lock itself.</param>
[ExcludeFromInterception]
internal ref struct LinkChunkWriter(LinkChunkQueue queue, LinkSendBuffer sendBuffer, u32 channel = 0,
    Lock.Scope scope = default)
{
    /// <summary>As many bytes always fit one chunk.</summary>
    public const i32 MaxInOne = LinkSegmentPool.DefaultSegmentSize - LinkMuxConnection.MaxHeaderLength;

    private Lock.Scope _scope = scope;

    /// <summary>Has room for everything <see cref="Start"/> announced; null if that takes more than one.</summary>
    private LinkSendChunk? _whole;

    /// <summary>There is a full chunk, so waiting for more to send with it gains nothing.</summary>
    public readonly bool HasFullChunk => queue.Count > 1;

    /// <param name="bytes">What follows until the next start. If it fits one chunk, it isn't split.</param>
    public void Start(i64 bytes)
    {
        _whole = bytes <= MaxInOne ? queue.WithRoom(HeaderLength((i32)bytes) + (i32)bytes, sendBuffer) : null;
        if (_whole is not null) WriteHeader(_whole, (i32)bytes);
    }

    public readonly void Write(ReadOnlySpan<u8> data)
    {
        while (!data.IsEmpty)
        {
            var chunk = _whole;
            var length = data.Length;
            if (chunk is null)
            {
                chunk = queue.WithRoom(LinkMuxConnection.MaxHeaderLength + 1, sendBuffer);
                length = i32.Min(length, chunk.Remaining - LinkMuxConnection.MaxHeaderLength);
                WriteHeader(chunk, length);
            }

            data[..length].CopyTo(chunk.Free);
            chunk.Length += length;
            chunk.Counted += length;
            data = data[length..];
        }
    }

    public void Dispose() => _scope.Dispose();

    private readonly i32 HeaderLength(i32 bytes) => channel == 0 ? 0 : LinkMuxConnection.HeaderLength(channel, bytes);

    private readonly void WriteHeader(LinkSendChunk chunk, i32 bytes)
    {
        if (channel != 0) chunk.Length += LinkMuxConnection.WriteHeader(chunk.Free, channel, bytes);
    }
}
