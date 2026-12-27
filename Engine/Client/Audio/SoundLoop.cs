using System.Numerics;

namespace Engine.Client.Audio;

/// <param name="Position">Null for a sound that isn't in the world.</param>
internal readonly record struct VoiceState(Vector3? Position, f32 Volume, f32 Pitch);

/// <summary>
/// A sound that repeats until it is stopped. Everything can be changed from any thread, and changes don't click.
/// </summary>
public sealed class SoundLoop : IDisposable
{
    private readonly AudioPlayer? _player;
    private readonly Lock _sync;
    private VoiceState _state;
    private bool _isStopped;

    /// <param name="sync">That of the player, which it holds whenever it uses the loop.</param>
    /// <param name="player">Null for a loop that nobody hears.</param>
    internal SoundLoop(Lock sync, AudioPlayer? player, u32 id, u32 sound, VoiceState state)
    {
        _sync = sync;
        _player = player;
        Id = id;
        Sound = sound;
        _state = state;
    }

    internal u32 Id { get; }
    internal u32 Sound { get; }
    internal VoiceState State => _state;

    /// <summary>Null if it isn't in the world. Setting it puts it there.</summary>
    public Vector3? Position
    {
        get
        {
            using var scope = _sync.EnterScope();
            return _state.Position;
        }
        set
        {
            using var scope = _sync.EnterScope();
            Change(_state with { Position = value });
        }
    }

    public f32 Volume
    {
        get
        {
            using var scope = _sync.EnterScope();
            return _state.Volume;
        }
        set
        {
            using var scope = _sync.EnterScope();
            Change(_state with { Volume = value });
        }
    }

    /// <summary>Playback speed: 2 is an octave higher.</summary>
    public f32 Pitch
    {
        get
        {
            using var scope = _sync.EnterScope();
            return _state.Pitch;
        }
        set
        {
            using var scope = _sync.EnterScope();
            Change(_state with { Pitch = value });
        }
    }

    public bool IsStopped
    {
        get
        {
            using var scope = _sync.EnterScope();
            return _isStopped;
        }
    }

    /// <summary>Fades it out within a few milliseconds. It can't be started again.</summary>
    public void Stop()
    {
        using var scope = _sync.EnterScope();
        if (_isStopped) return;
        _isStopped = true;
        _player?.LoopStopped(this);
    }

    public void Dispose() => Stop();

    private void Change(VoiceState state)
    {
        if (_isStopped || state == _state) return;
        _state = state;
        _player?.LoopChanged(this);
    }
}
