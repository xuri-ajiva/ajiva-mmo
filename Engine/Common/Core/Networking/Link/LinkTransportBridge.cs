using System.Buffers;
using System.Collections.Concurrent;
using Engine.Interception;
using Microsoft.Extensions.Logging;

namespace Engine.Common.Core.Networking.Link;

/// <summary>
/// Forwards Link's control and unidirectional streams verbatim between two <see cref="ILinkTransportConnection"/>s
/// (for example a browser's WebSocket <see cref="Mux.LinkMuxConnection"/> and a backend QUIC connection) without
/// parsing or deserializing RPC payloads.
/// </summary>
/// <remarks>
/// Designed as the transport layer of a thin edge proxy. A future smart fan-out proxy can replace this bridge with
/// Link-level termination (accepting client <see cref="LinkServerConnection"/>s and multiplexing chunk streams from
/// workers) while keeping the same WebSocket endpoint surface.
/// </remarks>
[ExcludeFromInterception]
public static class LinkTransportBridge
{
    private const i32 CopyBufferSize = 2 * LinkChunkWriter.MaxInOne;
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Bridges <paramref name="frontend"/> (server side, facing the client) and <paramref name="backend"/>
    /// (client side, facing the upstream Link server) until either side closes or <paramref name="token"/> cancels.
    /// Disposes both connections before returning.
    /// </summary>
    public static async Task RunAsync(
        ILinkTransportConnection frontend,
        ILinkTransportConnection backend,
        ILogger? logger = null,
        CancellationToken token = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var streamTasks = new ConcurrentDictionary<Task, byte>();
        LinkTransportStream? frontControl = null;
        LinkTransportStream? backControl = null;
        i32 closePropagated = 0;

        try
        {
            frontControl = await frontend.AcceptControlStreamAsync(stop.Token);
            backControl = await backend.OpenControlStreamAsync(stop.Token);

            var controlFrontToBack = CopyHalfAsync(frontControl, backControl, stop.Token);
            var controlBackToFront = CopyHalfAsync(backControl, frontControl, stop.Token);
            var frontToBack = PumpInboundStreamsAsync(frontend, backend, "frontend->backend");
            var backToFront = PumpInboundStreamsAsync(backend, frontend, "backend->frontend");

            await Task.WhenAll(frontToBack, backToFront, controlFrontToBack, controlBackToFront);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await PropagateCloseAsync(frontend, LinkCodes.ServerShutdown);
            await PropagateCloseAsync(backend, LinkCodes.ServerShutdown);
        }
        catch (Exception e)
        {
            logger?.LogDebug(e, "Link bridge {Frontend} <-> {Backend} ended", frontend.RemoteEndPoint, backend.RemoteEndPoint);
            await stop.CancelAsync();
        }
        finally
        {
            await stop.CancelAsync();
            if (!streamTasks.IsEmpty)
                await Task.WhenAny(Task.WhenAll(streamTasks.Keys), Task.Delay(ShutdownGrace));

            if (frontControl is not null) await DisposeQuietly(frontControl);
            if (backControl is not null) await DisposeQuietly(backControl);
            await DisposeQuietly(frontend);
            await DisposeQuietly(backend);
        }

        async Task PumpInboundStreamsAsync(ILinkTransportConnection source, ILinkTransportConnection destination,
            string direction)
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var inbound = await source.AcceptInboundStreamAsync(stop.Token);
                    var task = ForwardUniStreamAsync(inbound, destination, direction);
                    streamTasks.TryAdd(task, 0);
                    _ = task.ContinueWith(t => streamTasks.TryRemove(t, out _), TaskScheduler.Default);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                var info = source.Classify(e);
                logger?.LogDebug(e, "Link bridge {Direction} closed: {Reason}", direction, info);
                if (Interlocked.Exchange(ref closePropagated, 1) == 0)
                {
                    await PropagateCloseAsync(destination, info.ErrorCode ?? LinkCodes.Normal);
                    await stop.CancelAsync();
                }
            }
        }

        async Task ForwardUniStreamAsync(LinkTransportStream inbound, ILinkTransportConnection destination,
            string direction)
        {
            LinkTransportStream? outbound = null;
            try
            {
                outbound = await destination.OpenOutboundStreamAsync(stop.Token);
                await CopyHalfAsync(inbound, outbound, stop.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                logger?.LogDebug(e, "Link bridge {Direction} stream {StreamId} ended", direction, inbound.Id);
            }
            finally
            {
                await DisposeQuietly(inbound);
                if (outbound is not null) await DisposeQuietly(outbound);
            }
        }

        static async Task CopyHalfAsync(LinkTransportStream source, LinkTransportStream destination, CancellationToken ct)
        {
            var buffer = ArrayPool<u8>.Shared.Rent(CopyBufferSize);
            try
            {
                while (true)
                {
                    var read = await source.Stream.ReadAsync(buffer.AsMemory(0, CopyBufferSize), ct);
                    if (read == 0) break;
                    await destination.Stream.WriteAsync(buffer.AsMemory(0, read), ct);
                }

                destination.CompleteWrites();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
            }
            finally
            {
                ArrayPool<u8>.Shared.Return(buffer);
            }
        }

        static async Task PropagateCloseAsync(ILinkTransportConnection connection, i64 errorCode)
        {
            try
            {
                using var cts = new CancellationTokenSource(ShutdownGrace);
                await connection.CloseAsync(errorCode, cts.Token);
            }
#pragma warning disable ERP022 // Best-effort close propagation during teardown.
            catch (Exception)
            {
            }
#pragma warning restore ERP022
        }

        static async ValueTask DisposeQuietly(IAsyncDisposable disposable)
        {
            try
            {
                await disposable.DisposeAsync();
            }
#pragma warning disable ERP022 // Best-effort cleanup during teardown.
            catch (Exception)
            {
            }
#pragma warning restore ERP022
        }
    }
}
