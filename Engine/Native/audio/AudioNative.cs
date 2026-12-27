// C# declarations for ajiva_mixer.h and ajiva_audio.h. Keep the files in step: change a signature in both, and bump
// AJIVA_AUDIO_ABI_VERSION and AbiVersion together. Compiled into Engine.Client.Audio (see its .csproj).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Ajiva.Native;

internal static unsafe partial class AudioNative
{
    public const string Library = "ajiva_audio";

    /// <summary>AJIVA_AUDIO_ABI_VERSION of the headers these declarations match.</summary>
    public const uint AbiVersion = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct MixerStats
    {
        public uint Heard;
        public uint Tracked;
        public uint Dropped;
    }

    [InlineArray(256)]
    public struct DeviceName
    {
        private byte _first;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceInfo
    {
        public DeviceName Name;
        public uint SampleRate;
        public uint Channels;
        public uint PeriodFrames;
        public uint QueueFrames;
        public float LatencyMs;
        public uint Underruns;
        public uint IsRunning;
    }

    [LibraryImport(Library, EntryPoint = "ajiva_audio_abi_version")]
    public static partial uint AbiVersionOfLibrary();

    [LibraryImport(Library, EntryPoint = "ajiva_mixer_bytes")]
    public static partial uint MixerBytes();

    [LibraryImport(Library, EntryPoint = "ajiva_mixer_init")]
    public static partial void* MixerInit(void* memory, uint maxVoices);

    [LibraryImport(Library, EntryPoint = "ajiva_mixer_set_sound")]
    public static partial uint MixerSetSound(void* mixer, uint index, float* left, float* right, float* mono,
        uint frames, uint sampleRate, float nearDistance, float farDistance);

    [LibraryImport(Library, EntryPoint = "ajiva_mixer_submit")]
    public static partial uint MixerSubmit(void* mixer, void* command, uint keepFree);

    [LibraryImport(Library, EntryPoint = "ajiva_mixer_mix")]
    public static partial void MixerMix(void* mixer, float* stereo, uint frames, uint sampleRate);

    [LibraryImport(Library, EntryPoint = "ajiva_mixer_get_stats")]
    public static partial void MixerGetStats(void* mixer, MixerStats* stats);

    [LibraryImport(Library, EntryPoint = "ajiva_audio_open", StringMarshalling = StringMarshalling.Utf8)]
    public static partial void* Open(void* mixer, string? name, float queueMs, byte* error, uint errorBytes);

    [LibraryImport(Library, EntryPoint = "ajiva_audio_close")]
    public static partial void Close(void* device);

    [LibraryImport(Library, EntryPoint = "ajiva_audio_get_info")]
    public static partial void GetInfo(void* device, DeviceInfo* info);
}
