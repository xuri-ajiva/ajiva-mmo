using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using Engine.Client.Audio;

namespace Engine.Client.Browser;

/// <summary>
/// Plays through the browser's Web Audio. The mixer runs on its audio thread, see <c>wwwroot/audio.js</c>. Browsers stay
/// silent until the user has clicked or pressed a key.
/// </summary>
internal sealed class BrowserAudioBackend : IAudioBackend
{
    public BrowserAudioBackend(AudioConfiguration configuration) =>
        AudioInterop.Start(configuration.MaxVoices, Unsafe.SizeOf<AudioCommand>());

    /// <summary>False if the page isn't allowed to share memory with its audio thread.</summary>
    public static bool IsSupported => AudioInterop.IsSupported();

    public bool IsRunning => AudioInterop.IsRunning();

    public AudioStats? Stats
    {
        get
        {
            if (!IsRunning) return null;
            var stats = AudioInterop.GetStats();
            return new AudioStats("Web Audio", (i32)stats[0], TimeSpan.FromSeconds(stats[1] / stats[0]),
                TimeSpan.FromMilliseconds(stats[2]), stats[3] < 0 ? null : (i64)stats[3], (i32)stats[4], (i32)stats[5],
                (i64)stats[6]);
        }
    }

    public bool TryAddSound(u32 index, Sound sound)
    {
        f32[] samples = sound.IsStereo ? [.. sound.Left, .. sound.Right, .. sound.Mono] : sound.Left;
        return AudioInterop.AddSound((i32)index, MemoryMarshal.AsBytes(samples.AsSpan()), sound.Frames, sound.SampleRate,
            sound.Range.Near, sound.Range.Far);
    }

    public bool TrySubmit(in AudioCommand command, u32 keepFree)
    {
        var copy = command;
        return AudioInterop.Submit(MemoryMarshal.AsBytes(new Span<AudioCommand>(ref copy)), (i32)keepFree);
    }
}

/// <summary>Functions of <c>wwwroot/audio.js</c>.</summary>
internal static partial class AudioInterop
{
    private const string ModuleName = "audio.js";

    [JSImport("isSupported", ModuleName)]
    public static partial bool IsSupported();

    [JSImport("start", ModuleName)]
    public static partial void Start(int maxVoices, int commandBytes);

    [JSImport("isRunning", ModuleName)]
    public static partial bool IsRunning();

    [JSImport("addSound", ModuleName)]
    public static partial bool AddSound(int index, [JSMarshalAs<JSType.MemoryView>] Span<byte> samples, int frames,
        int sampleRate, float near, float far);

    [JSImport("submit", ModuleName)]
    public static partial bool Submit([JSMarshalAs<JSType.MemoryView>] Span<byte> command, int keepFree);

    [JSImport("getStats", ModuleName)]
    public static partial double[] GetStats();
}
