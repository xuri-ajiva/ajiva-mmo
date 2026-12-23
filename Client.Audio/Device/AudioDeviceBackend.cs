using System.Runtime.InteropServices;
using Ajiva.Native;

namespace Client.Audio.Device;

/// <summary>
/// Plays on an audio device of the desktop. The device's thread mixes in native code, so garbage collections don't
/// interrupt the sound. Without a device, or after losing it, it looks for one again every second.
/// </summary>
public sealed class AudioDeviceBackend : IAudioBackend, IDisposable
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);

    private readonly AudioConfiguration _configuration;
    private readonly ILogger<AudioDeviceBackend> _logger;
    private readonly NativeMixer _mixer;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _watching;
    private volatile AudioStats? _deviceStats;

    public AudioDeviceBackend(AudioConfiguration configuration, ILogger<AudioDeviceBackend> logger)
    {
        _configuration = configuration;
        _logger = logger;
        _mixer = new NativeMixer(configuration.MaxVoices);
        _watching = Task.Run(WatchAsync);
    }

    public bool IsRunning => _deviceStats is not null;

    public AudioStats? Stats
    {
        get
        {
            if (_deviceStats is not { } stats) return null;
            var mixer = _mixer.Stats;
            return stats with
            {
                HeardVoices = (i32)mixer.Heard, TrackedVoices = (i32)mixer.Tracked, DroppedSounds = mixer.Dropped,
            };
        }
    }

    public bool TryAddSound(u32 index, Sound sound) => _mixer.TryAddSound(index, sound);

    public bool TrySubmit(in AudioCommand command, u32 keepFree) => _mixer.TrySubmit(command, keepFree);

    public void Dispose()
    {
        if (_stopping.IsCancellationRequested) return;
        _stopping.Cancel();
        _watching.GetAwaiter().GetResult();
        _stopping.Dispose();
        _mixer.Dispose();
    }

    private async Task WatchAsync()
    {
        using var timer = new PeriodicTimer(CheckInterval);
        OutputDevice? device = null;
        string? lastError = null;
        try
        {
            do
            {
                if (device is null)
                {
                    device = OutputDevice.Open(_mixer, _configuration, out var error);
                    if (error is not null && error != lastError)
                        _logger.LogWarning("No sound, looking for a device every second: {Error}", error);
                    lastError = error;
                    if (device is not null) Report(null, _deviceStats = device.GetStats());
                    continue;
                }

                var stats = device.GetStats();
                Report(_deviceStats, stats);
                _deviceStats = stats;
                if (stats is not null) continue;
                device.Dispose();
                device = null;
            } while (await timer.WaitForNextTickAsync(_stopping.Token));
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            _logger.LogError(e, "The sound has stopped");
        }
        finally
        {
            _deviceStats = null;
            device?.Dispose();
        }
    }

    private void Report(AudioStats? before, AudioStats? now)
    {
        if (now is null)
            _logger.LogWarning("The audio device {Device} has stopped", before?.Output);
        else if (before?.Output != now.Output || before.SampleRate != now.SampleRate)
            _logger.LogInformation("Playing on {Device}: {SampleRate} Hz, {Period:F1} ms at once", now.Output,
                now.SampleRate, now.Period.TotalMilliseconds);
        else if (before.Latency is null && now.Latency is { } latency)
            _logger.LogInformation("Sounds are {Latency:F1} ms ahead of the audio device", latency.TotalMilliseconds);
        else if (now.Underruns > before.Underruns)
            _logger.LogDebug("The audio device ran out of sound {Count} times within a second",
                now.Underruns - before.Underruns);
    }

    /// <summary>An open device. Only for one thread at a time.</summary>
    private sealed unsafe class OutputDevice : IDisposable
    {
        private readonly void* _handle;

        private OutputDevice(void* handle) => _handle = handle;

        /// <returns>Null if there is none, with the reason.</returns>
        public static OutputDevice? Open(NativeMixer mixer, AudioConfiguration configuration, out string? error)
        {
            const i32 errorBytes = 256;
            var message = stackalloc u8[errorBytes];
            var handle = AudioNative.Open(mixer.Handle, configuration.Device,
                (u32)Math.Max(1, configuration.PeriodMilliseconds), message, errorBytes);
            error = handle is null ? Marshal.PtrToStringUTF8((nint)message) : null;
            return handle is null ? null : new OutputDevice(handle);
        }

        /// <returns>Null if it has stopped.</returns>
        public AudioStats? GetStats()
        {
            AudioNative.DeviceInfo info;
            AudioNative.GetInfo(_handle, &info);
            return info.IsRunning == 0
                ? null
                : new AudioStats(Marshal.PtrToStringUTF8((nint)(&info.Name)) ?? "", (i32)info.SampleRate,
                    TimeSpan.FromSeconds((f64)info.PeriodFrames / info.SampleRate),
                    info.LatencyMs > 0 ? TimeSpan.FromMilliseconds(info.LatencyMs) : null, info.Underruns, 0, 0, 0);
        }

        public void Dispose() => AudioNative.Close(_handle);
    }
}
