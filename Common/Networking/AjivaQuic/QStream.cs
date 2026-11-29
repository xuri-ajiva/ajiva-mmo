using System.Buffers;
using System.IO.Pipelines;
using Interception;
using System.Net.Quic;
using Common.Networking.Rpc;
using Microsoft.Extensions.Logging;

namespace Common.Networking.AjivaQuic;

/// <summary>
/// One QUIC stream with pipes in front of it. Outbound data is written by callers and pumped to QUIC on a
/// background task; inbound data is pumped from QUIC into <see cref="Reader"/>.
/// </summary>
[ExcludeFromInterception]
public sealed class QStream : IAsyncDisposable
{
    private const i32 PauseThreshold = 1024 * 1024;

    private static readonly PipeOptions PipeOptions = new(
        pauseWriterThreshold: PauseThreshold,
        resumeWriterThreshold: PauseThreshold / 2,
        useSynchronizationContext: false);

    private readonly QuicStream _stream;
    private readonly ILogger _logger;
    private readonly Action<QStream, Exception?> _onTerminated;
    private readonly CancellationToken _token;
    private readonly Pipe? _outbound, _inbound;
    private readonly Lock _writeLock = new();
    private readonly Task _writerTask = Task.CompletedTask, _readerTask = Task.CompletedTask;
    private volatile bool _closed;
    private i32 _disposed;

    /// <param name="onTerminated">
    /// Called once per direction when the transport ends: with <c>null</c> when the peer finished the stream
    /// cleanly, otherwise with the failure. Not called for shutdowns caused by <paramref name="token"/>.
    /// </param>
    public QStream(QuicStream stream, ILogger logger, Action<QStream, Exception?> onTerminated,
        CancellationToken token)
    {
        _stream = stream;
        _logger = logger;
        _onTerminated = onTerminated;
        _token = token;

        if (stream.CanWrite)
        {
            _outbound = new Pipe(PipeOptions);
            _writerTask = Task.Run(PumpOutAsync, CancellationToken.None);
        }

        if (stream.CanRead)
        {
            _inbound = new Pipe(PipeOptions);
            _readerTask = Task.Run(PumpInAsync, CancellationToken.None);
        }
    }

    public i64 Id => _stream.Id;
    public bool IsClosed => _closed;

    /// <summary>Inbound data. Only valid for streams that can read.</summary>
    public PipeReader Reader => _inbound?.Reader ?? throw new InvalidOperationException("Stream is write-only.");

    /// <summary>Completes when both pumps have stopped.</summary>
    public Task Completion => Task.WhenAll(_writerTask, _readerTask);

    /// <summary>Writes one framed call and waits for back-pressure. Thread safe.</summary>
    public void WriteMessage(u16 methodId, scoped ref SerializedMessage message)
    {
        if (_outbound is null) throw new InvalidOperationException("Stream is read-only.");

        var length = message.Length;
        if (length > RpcLimits.MaxPayloadBytes)
            throw new RpcException($"RPC payload of {length} bytes exceeds the {RpcLimits.MaxPayloadBytes} byte limit.");

        using var scope = _writeLock.EnterScope();
        ThrowIfClosed();
        try
        {
            var writer = _outbound.Writer;
            MessageHeader.Write(writer, methodId, (u32)length);
            foreach (var memory in message)
                writer.Write(memory.Span);

            var flush = writer.FlushAsync(_token);
            var result = flush.IsCompletedSuccessfully ? flush.Result : flush.AsTask().GetAwaiter().GetResult();
            if (result.IsCompleted || result.IsCanceled)
            {
                _closed = true;
                throw new RpcConnectionClosedException($"Stream {Id} was closed while sending.");
            }
        }
        catch (Exception e) when (e is not RpcException)
        {
            _closed = true;
            throw new RpcConnectionClosedException($"Stream {Id} was closed while sending.", e);
        }
    }

    /// <summary>Stops accepting writes; already buffered data is still sent, then the stream is finished.</summary>
    public void CompleteWrites()
    {
        if (_outbound is null) return;

        // A writer may be stuck on back-pressure towards a dead peer; don't wait on it forever.
        if (!_writeLock.TryEnter(TimeSpan.FromSeconds(1)))
        {
            _closed = true;
            return;
        }

        try
        {
            if (_closed) return;
            _closed = true;
            _outbound.Writer.Complete();
        }
        finally
        {
            _writeLock.Exit();
        }
    }

    /// <summary>Fails pending and future writes immediately, without flushing.</summary>
    internal void MarkClosed() => _closed = true;

    private void ThrowIfClosed()
    {
        if (_closed) throw new RpcConnectionClosedException($"Stream {Id} is closed.");
    }

    private async Task PumpOutAsync()
    {
        Exception? error = null;
        try
        {
            await _outbound!.Reader.CopyToAsync(_stream, _token);
            _stream.CompleteWrites();
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            error = e;
        }
        finally
        {
            _closed = true;
            await _outbound!.Reader.CompleteAsync(error);
        }

        if (error is not null && !_token.IsCancellationRequested)
            Notify(error);
    }

    private async Task PumpInAsync()
    {
        Exception? error = null;
        try
        {
            await _stream.CopyToAsync(_inbound!.Writer, _token);
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            error = e;
        }
        finally
        {
            // Complete cleanly even on failure so the reader can still dispatch what already arrived;
            // the failure itself is reported through the termination callback.
            await _inbound!.Writer.CompleteAsync();
        }

        if (!_token.IsCancellationRequested)
            Notify(error);
    }

    private void Notify(Exception? error)
    {
        try
        {
            _onTerminated(this, error);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error while handling termination of stream {StreamId}", Id);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _closed = true;
        try
        {
            await _stream.DisposeAsync();
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Error disposing stream {StreamId}", Id);
        }

        // Disposing the QUIC stream unblocks the pumps; don't wait forever if it doesn't.
        await Task.WhenAny(Completion, Task.Delay(TimeSpan.FromSeconds(2)));
    }

    public override string ToString() => $"QStream({Id})";
}
