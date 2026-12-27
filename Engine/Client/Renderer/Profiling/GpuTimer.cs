using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.Renderer.Profiling;

/// <summary>
/// Measures how long the GPU spends in each pass of a frame. Every pass writes a timestamp where it begins and where it
/// ends, see <see cref="Pass"/>.
/// </summary>
/// <remarks>
/// Needs a device with <see cref="FeatureName.TimestampQuery"/>. A pass reaches the GPU in one submission, so its time
/// holds no waiting for the CPU; <see cref="GpuFrameTimes.BetweenPasses"/> does. Dawn rounds timestamps unless its
/// <c>timestamp_quantization</c> toggle is off.
/// </remarks>
public sealed class GpuTimer : IDisposable
{
    private const u32 MaxPasses = 512; // 32 light shadow maps alone are 224.
    private const u32 MaxTimestamps = MaxPasses * 2;

    private readonly Device _device;
    private readonly QuerySet _queries;
    private readonly Buffer _resolved;
    private readonly Buffer _readback;
    private readonly string[] _labels = new string[MaxPasses];
    private u32 _count;

    // A copy to the CPU on its way: the readback buffer's mapping and the labels of the passes it holds.
    private (Task<MapAsyncStatus> Map, string[] Labels)? _pending;

    public GpuTimer(Device device)
    {
        _device = device;
        _queries = device.CreateQuerySet(new QuerySetDescriptor
            { Label = "GpuTimer", Type = QueryType.Timestamp, Count = MaxTimestamps });
        _resolved = device.CreateBuffer(new BufferDescriptor
        {
            Label = "GpuTimer Resolved",
            Usage = BufferUsage.QueryResolve | BufferUsage.CopySrc,
            Size = MaxTimestamps * sizeof(u64),
        });
        _readback = device.CreateBuffer(new BufferDescriptor
        {
            Label = "GpuTimer Readback",
            Usage = BufferUsage.MapRead | BufferUsage.CopyDst,
            Size = MaxTimestamps * sizeof(u64),
        });
    }

    /// <summary>Starts a frame: forgets the passes of the last one.</summary>
    public void Begin() => _count = 0;

    /// <summary>
    /// The timestamps for the next pass of the frame, for its descriptor. Call in submission order, and only for a pass
    /// that will be submitted this frame. Passes with the same <paramref name="label"/> are reported as one.
    /// </summary>
    /// <returns>Null, which leaves the pass untimed, past <see cref="MaxPasses"/> in a frame.</returns>
    public PassTimestampWrites? Pass(string label)
    {
        if (_count == MaxPasses) return null;
        var index = _count++;
        _labels[index] = label;
        return new PassTimestampWrites
        {
            QuerySet = _queries,
            BeginningOfPassWriteIndex = index * 2,
            EndOfPassWriteIndex = index * 2 + 1,
        };
    }

    /// <summary>Waits for the GPU and returns the frame's times; null when the frame timed no pass.</summary>
    /// <remarks>Call after the frame's last submission and before the next <see cref="Begin"/>.</remarks>
    public async Task<GpuFrameTimes?> ReadAsync(Queue queue, CancellationToken token = default)
    {
        if (_pending is { } earlier) await earlier.Map.WaitAsync(token);
        TryTake();
        if (!Request(queue)) return null;
        await _pending!.Value.Map.WaitAsync(token);
        return TryTake() ?? throw new InvalidOperationException("The timestamp read-back finished without times.");
    }

    /// <summary>
    /// Starts copying the frame's timestamps to the CPU, for <see cref="TryTake"/> to pick up in a later frame, without
    /// waiting. Returns false, and copies nothing, while an earlier copy is still on its way or the frame timed no pass.
    /// </summary>
    /// <remarks>Call after the frame's last submission and before the next <see cref="Begin"/>.</remarks>
    public bool Request(Queue queue)
    {
        if (_pending is not null || _count == 0) return false;

        using (var commands = _device.CreateCommandEncoder(new CommandEncoderDescriptor { Label = "GpuTimer Read" }))
        {
            commands.ResolveQuerySet(_queries, 0, _count * 2, _resolved, 0);
            commands.CopyBufferToBuffer(_resolved, 0, _readback, 0, _count * 2 * sizeof(u64));
            queue.Submit([commands.Finish()]);
        }

        _pending = (_readback.MapAsync(MapMode.Read), _labels[..(int)_count]);
        return true;
    }

    /// <summary>The times of the last <see cref="Request"/> once they reached the CPU, else null.</summary>
    public GpuFrameTimes? TryTake()
    {
        if (_pending is not { Map.IsCompleted: true } pending) return null;
        _pending = null;

        var status = pending.Map.Result;
        if (status != MapAsyncStatus.Success)
            throw new InvalidOperationException($"Mapping the timestamp buffer failed with {status}.");

        GpuFrameTimes? times = null;
        try
        {
            _readback.GetConstMappedRange<u64>(0, (u32)pending.Labels.Length * 2,
                ticks => times = GpuFrameTimes.From(pending.Labels, ticks));
        }
        finally
        {
            _readback.Unmap();
        }

        return times;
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
