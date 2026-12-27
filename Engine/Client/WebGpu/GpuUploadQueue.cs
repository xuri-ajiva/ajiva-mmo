using System.Diagnostics;

namespace Engine.Client.WebGpu;

/// <summary>When <see cref="GpuUploadQueue"/> runs an upload.</summary>
public enum UploadPacing
{
    /// <summary>On the thread that asks, right away. Only native Dawn allows that (its device lock).</summary>
    Immediate,

    /// <summary>In the render loop's Upload stage at the start of a frame, within the per-frame limits.</summary>
    FrameStage,
}

/// <summary>What one frame's Upload stage ran, plus immediate uploads finished since the previous frame.</summary>
public readonly record struct UploadFrame(i32 Uploads, u64 Bytes, f64 Milliseconds)
{
    public bool IsEmpty => Uploads == 0;
}

/// <summary>
/// Puts GPU uploads (creating resources and writing their data) where the render loop wants them. Loaders do their
/// CPU work on their own threads and hand the GPU part here; with <see cref="UploadPacing.FrameStage"/> it runs on the
/// render thread in <see cref="RunFrame"/>, within <see cref="MaxUploadsPerFrame"/> and <see cref="MaxBytesPerFrame"/>.
/// The settings are meant to be changed at runtime by tools. Any thread may enqueue; <see cref="RunFrame"/> belongs to
/// the render loop.
/// </summary>
public sealed class GpuUploadQueue : IDisposable
{
    private readonly Lock _lock = new();
    private readonly Queue<PendingUpload> _pending = new();
    private i32 _immediateUploads;
    private u64 _immediateBytes;
    private i64 _immediateTicks;
    private bool _disposed;

    public UploadPacing Pacing { get; set; } = UploadPacing.FrameStage;

    /// <summary>0 = no limit. A frame always runs at least one upload, unless paused.</summary>
    public i32 MaxUploadsPerFrame { get; set; }

    /// <summary>0 = no limit. An upload larger than the limit still runs, alone in its frame.</summary>
    public u64 MaxBytesPerFrame { get; set; }

    /// <summary>Holds queued uploads (and new ones, in <see cref="UploadPacing.FrameStage"/>) until unpaused.</summary>
    public bool Paused { get; set; }

    /// <summary>Runs one frame's worth of uploads in the next frame even while paused.</summary>
    public bool StepOnce { get; set; }

    public i32 PendingCount
    {
        get
        {
            lock (_lock) return _pending.Count;
        }
    }

    public u64 PendingBytes
    {
        get
        {
            lock (_lock) return _pending.Aggregate(0ul, (sum, upload) => sum + upload.Bytes);
        }
    }

    /// <summary>
    /// Runs <paramref name="upload"/> as <see cref="Pacing"/> says and returns its result. <paramref name="bytes"/> is
    /// what it writes to the GPU, for the per-frame limit. An upload whose token is cancelled before it runs is skipped.
    /// </summary>
    public Task<T> Upload<T>(string label, u64 bytes, Func<T> upload, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Pacing == UploadPacing.FrameStage || Paused || _pending.Count > 0)
            {
                var pending = new PendingUpload<T>(label, bytes, upload, token);
                _pending.Enqueue(pending);
                return pending.Result.Task;
            }
        }

        var started = Stopwatch.GetTimestamp();
        try
        {
            return Task.FromResult(upload());
        }
        catch (Exception e)
        {
            return Task.FromException<T>(e);
        }
        finally
        {
            Interlocked.Increment(ref _immediateUploads);
            Interlocked.Add(ref _immediateBytes, bytes);
            Interlocked.Add(ref _immediateTicks, Stopwatch.GetTimestamp() - started);
        }
    }

    /// <summary>What the last <see cref="RunFrame"/> returned. Render thread only.</summary>
    public UploadFrame LastFrame { get; private set; }

    /// <summary>The frame's Upload stage. Render thread only.</summary>
    public UploadFrame RunFrame()
    {
        var started = Stopwatch.GetTimestamp();
        var uploads = 0;
        var bytes = 0ul;
        while (TakeNext(uploads, bytes) is { } next)
        {
            if (!next.Run()) continue;
            uploads++;
            bytes += next.Bytes;
        }

        var frameTicks = Stopwatch.GetTimestamp() - started;
        lock (_lock) StepOnce = false;

        uploads += Interlocked.Exchange(ref _immediateUploads, 0);
        bytes += Interlocked.Exchange(ref _immediateBytes, 0);
        frameTicks += Interlocked.Exchange(ref _immediateTicks, 0);
        return LastFrame = new UploadFrame(uploads, bytes,
            uploads == 0 ? 0 : Stopwatch.GetElapsedTime(0, frameTicks).TotalMilliseconds);
    }

    private PendingUpload? TakeNext(i32 uploadsSoFar, u64 bytesSoFar)
    {
        lock (_lock)
        {
            if (Paused && !StepOnce) return null;
            if (!_pending.TryPeek(out var next)) return null;
            if (uploadsSoFar > 0)
            {
                if (MaxUploadsPerFrame > 0 && uploadsSoFar >= MaxUploadsPerFrame) return null;
                if (MaxBytesPerFrame > 0 && bytesSoFar + next.Bytes > MaxBytesPerFrame) return null;
            }

            return _pending.Dequeue();
        }
    }

    /// <summary>Cancels what is still queued.</summary>
    public void Dispose()
    {
        PendingUpload[] cancelled;
        lock (_lock)
        {
            _disposed = true;
            cancelled = [.. _pending];
            _pending.Clear();
        }

        foreach (var upload in cancelled) upload.Cancel();
    }

    private abstract class PendingUpload(string label, u64 bytes)
    {
        public string Label { get; } = label;
        public u64 Bytes { get; } = bytes;
        /// <summary>Runs the upload; false when it was skipped because its token was cancelled.</summary>
        public abstract bool Run();
        public abstract void Cancel();
    }

    private sealed class PendingUpload<T>(string label, u64 bytes, Func<T> upload, CancellationToken token)
        : PendingUpload(label, bytes)
    {
        public TaskCompletionSource<T> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool Run()
        {
            if (token.IsCancellationRequested)
            {
                Result.TrySetCanceled(token);
                return false;
            }

            try
            {
                Result.TrySetResult(upload());
            }
            catch (Exception e)
            {
                Result.TrySetException(e);
            }

            return true;
        }

        public override void Cancel() => Result.TrySetCanceled();
    }
}
