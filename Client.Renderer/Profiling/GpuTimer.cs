using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Client.Renderer.Profiling;

/// <summary>
/// Measures how long the GPU spends between points of a frame. Each <see cref="Mark"/> submits an empty compute pass
/// that writes a timestamp when the GPU reaches it, so the span before a mark is the work submitted before it.
/// </summary>
/// <remarks>
/// Needs a device with <see cref="FeatureName.TimestampQuery"/>. The GPU may overlap work across a mark, so spans are
/// a breakdown of the frame, not exact per-pass costs; their sum is the frame. A span also holds any time the GPU sat
/// idle waiting for the next submission. Dawn rounds timestamps unless its
/// <c>timestamp_quantization</c> toggle is off.
/// </remarks>
public sealed class GpuTimer : IDisposable
{
    private const u32 MaxMarks = 32;

    private readonly Device _device;
    private readonly QuerySet _queries;
    private readonly Buffer _resolved;
    private readonly Buffer _readback;
    private readonly string[] _labels = new string[MaxMarks];
    private u32 _count;

    // A copy to the CPU on its way: the readback buffer's mapping and the labels of the spans it holds.
    private (Task<MapAsyncStatus> Map, string[] Labels)? _pending;

    public GpuTimer(Device device)
    {
        _device = device;
        _queries = device.CreateQuerySet(new QuerySetDescriptor
            { Label = "GpuTimer", Type = QueryType.Timestamp, Count = MaxMarks });
        _resolved = device.CreateBuffer(new BufferDescriptor
        {
            Label = "GpuTimer Resolved",
            Usage = BufferUsage.QueryResolve | BufferUsage.CopySrc,
            Size = MaxMarks * sizeof(u64),
        });
        _readback = device.CreateBuffer(new BufferDescriptor
        {
            Label = "GpuTimer Readback",
            Usage = BufferUsage.MapRead | BufferUsage.CopyDst,
            Size = MaxMarks * sizeof(u64),
        });
    }

    /// <summary>Starts a frame: forgets the marks of the last one and writes the first timestamp.</summary>
    public void Begin(Queue queue)
    {
        _count = 0;
        Mark(queue, "");
    }

    /// <summary>Ends the span that began at the previous mark; <paramref name="label"/> names that span.</summary>
    /// <remarks>Marks past the 32nd of a frame are dropped.</remarks>
    public void Mark(Queue queue, string label)
    {
        if (_count == MaxMarks) return;
        _labels[_count] = label;
        using var commands = _device.CreateCommandEncoder(new CommandEncoderDescriptor { Label = "GpuTimer Mark" });
        using (commands.BeginComputePass(new ComputePassDescriptor
               {
                   Label = "GpuTimer Mark",
                   TimestampWrites = new PassTimestampWrites
                   {
                       QuerySet = _queries,
                       BeginningOfPassWriteIndex = _count,
                       EndOfPassWriteIndex = WebGpuSharp.FFI.WebGPU_FFI.QUERY_SET_INDEX_UNDEFINED,
                   },
               }))
        {
        }

        queue.Submit([commands.Finish()]);
        _count++;
    }

    /// <summary>Waits for the GPU and returns the frame's spans, in milliseconds, in mark order.</summary>
    /// <remarks>Call after the frame's last mark and before the next <see cref="Begin"/>.</remarks>
    public async Task<(string Label, double Milliseconds)[]> ReadAsync(Queue queue, CancellationToken token = default)
    {
        if (_pending is { } earlier) await earlier.Map.WaitAsync(token);
        TryTakeSpans();
        if (!RequestSpans(queue)) return [];
        await _pending!.Value.Map.WaitAsync(token);
        return TryTakeSpans() ?? throw new InvalidOperationException("The timestamp read-back finished without spans.");
    }

    /// <summary>
    /// Starts copying the frame's spans to the CPU, for <see cref="TryTakeSpans"/> to pick up in a later frame, without
    /// waiting. Returns false, and copies nothing, while an earlier copy is still on its way or the frame has no span.
    /// </summary>
    /// <remarks>Call after the frame's last mark and before the next <see cref="Begin"/>.</remarks>
    public bool RequestSpans(Queue queue)
    {
        var count = _count;
        if (_pending is not null || count < 2) return false;

        using (var commands = _device.CreateCommandEncoder(new CommandEncoderDescriptor { Label = "GpuTimer Read" }))
        {
            commands.ResolveQuerySet(_queries, 0, count, _resolved, 0);
            commands.CopyBufferToBuffer(_resolved, 0, _readback, 0, count * sizeof(u64));
            queue.Submit([commands.Finish()]);
        }

        _pending = (_readback.MapAsync(MapMode.Read), _labels[..(int)count]);
        return true;
    }

    /// <summary>The spans of the last <see cref="RequestSpans"/> once they reached the CPU, else null.</summary>
    public (string Label, double Milliseconds)[]? TryTakeSpans()
    {
        if (_pending is not { Map.IsCompleted: true } pending) return null;
        _pending = null;

        var status = pending.Map.Result;
        if (status != MapAsyncStatus.Success)
            throw new InvalidOperationException($"Mapping the timestamp buffer failed with {status}.");

        var labels = pending.Labels;
        var spans = new (string, double)[labels.Length - 1];
        try
        {
            _readback.GetConstMappedRange<u64>(0, (u32)labels.Length, ticks =>
            {
                // Timestamps count nanoseconds. A span can come out negative when the GPU reorders work; clamp it.
                for (var i = 1; i < labels.Length; i++)
                    spans[i - 1] = (labels[i], Math.Max(0, (i64)(ticks[i] - ticks[i - 1])) / 1e6);
            });
        }
        finally
        {
            _readback.Unmap();
        }

        return spans;
    }

    public void Dispose()
    {
        _queries.Destroy();
        _queries.Dispose();
        _resolved.Destroy();
        _resolved.Dispose();
        _readback.Destroy();
        _readback.Dispose();
    }
}
