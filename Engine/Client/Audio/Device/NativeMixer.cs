using System.Runtime.InteropServices;
using Ajiva.Native;

namespace Engine.Client.Audio.Device;

/// <summary>The mixer of the desktop, see Engine/Native/audio/ajiva_mixer.h, and all memory it uses.</summary>
/// <remarks>
/// <see cref="Mix"/> may run at the same time as one of the others. A device that mixes must be closed before the mixer
/// is disposed.
/// </remarks>
internal sealed unsafe class NativeMixer : IDisposable
{
    private readonly void* _memory;
    private readonly List<nint> _samples = [];
    private bool _isDisposed;

    public NativeMixer(i32 maxVoices)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxVoices);
        if (AudioNative.AbiVersionOfLibrary() is var version && version != AudioNative.AbiVersion)
            throw new InvalidOperationException(
                $"{AudioNative.Library} has version {version}, expected {AudioNative.AbiVersion}. Run: dotnet run Engine/Native/build.cs -- audio");

        _memory = NativeMemory.AllocZeroed(AudioNative.MixerBytes());
        Handle = AudioNative.MixerInit(_memory, (u32)maxVoices);
    }

    public void* Handle { get; }

    public AudioNative.MixerStats Stats
    {
        get
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            AudioNative.MixerStats stats;
            AudioNative.MixerGetStats(Handle, &stats);
            return stats;
        }
    }

    public bool TryAddSound(u32 index, Sound sound)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        var left = Copy(sound.Left);
        var right = sound.IsStereo ? Copy(sound.Right) : left;
        var mono = sound.IsStereo ? Copy(sound.Mono) : left;
        return AudioNative.MixerSetSound(Handle, index, left, right, mono, (u32)sound.Frames, (u32)sound.SampleRate,
            sound.Range.Near, sound.Range.Far) != 0;
    }

    public bool TrySubmit(in AudioCommand command, u32 keepFree)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        fixed (AudioCommand* pointer = &command) return AudioNative.MixerSubmit(Handle, pointer, keepFree) != 0;
    }

    /// <param name="stereo">Gets the next frames, left and right in turn.</param>
    public void Mix(Span<f32> stereo, i32 sampleRate)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        fixed (f32* pointer = stereo) AudioNative.MixerMix(Handle, pointer, (u32)stereo.Length / 2, (u32)sampleRate);
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        foreach (var samples in _samples) NativeMemory.Free((void*)samples);
        NativeMemory.Free(_memory);
    }

    private f32* Copy(f32[] samples)
    {
        var copy = (f32*)NativeMemory.Alloc((nuint)samples.Length, sizeof(f32));
        samples.CopyTo(new Span<f32>(copy, samples.Length));
        _samples.Add((nint)copy);
        return copy;
    }
}
