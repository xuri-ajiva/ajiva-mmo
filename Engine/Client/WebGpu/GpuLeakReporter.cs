using System.Diagnostics.Metrics;
using WebGpuSharp;

namespace Engine.Client.WebGpu;

/// <summary>
/// Turns WebGPUSharp's leak queue into log entries and publishes handle counts as metrics. A leak is a WebGPU object
/// that was never disposed and got released by its finalizer instead.
/// </summary>
public sealed class GpuLeakReporter : IDisposable
{
    public const string MeterName = "Ajiva.WebGpu";

    private readonly ILogger<GpuLeakReporter> _logger;
    private readonly Meter _meter;

    public GpuLeakReporter(IMeterFactory meterFactory, ILogger<GpuLeakReporter> logger)
    {
        _logger = logger;
        _meter = meterFactory.Create(MeterName);
        _meter.CreateObservableGauge("ajiva.webgpu.handles.live",
            () => (long)WebGpuSafeHandle.GetTotalActiveHandles(), unit: "{handle}",
            description: "WebGPU objects currently referenced from managed code");
        _meter.CreateObservableCounter("ajiva.webgpu.handles.leaked", () => WebGpuSafeHandle.LeakCount,
            unit: "{handle}", description: "WebGPU objects released by a finalizer instead of Dispose");
    }

    /// <summary>
    /// Logs the leaks found since the last call. Call it from the render loop's Retire stage; finalizers only queue
    /// the reports. Turn on <see cref="GpuOptions.TrackAllocations"/> to get the allocation site of each leak.
    /// </summary>
    /// <returns>The number of leaks reported.</returns>
    public int ReportLeaks()
    {
        var reported = 0;
        while (WebGpuSafeHandle.TryDequeueLeak(out var leak))
        {
            reported++;
            if (leak.AllocationStackTrace is { } stackTrace)
                _logger.LogWarning("Leaked {HandleType} 0x{Address:X}, created at:\n{StackTrace}",
                    leak.HandleType.Name, leak.Address, stackTrace);
            else
                _logger.LogWarning("Leaked {HandleType} 0x{Address:X}", leak.HandleType.Name, leak.Address);
        }

        return reported;
    }

    public void Dispose() => _meter.Dispose();
}
