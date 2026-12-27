using System.Numerics;

namespace Engine.Client.Audio;

/// <summary>
/// The side of the audio that games use. It keeps what is meant to be heard and tells the mixer of an
/// <see cref="IAudioBackend"/> about it, whichever that is.
/// </summary>
public sealed class AudioPlayer : IAudio
{
    /// <summary>
    /// Places in the queue to the mixer that sounds that play once leave for everything else: one of those less isn't
    /// noticed, a loop that doesn't stop is.
    /// </summary>
    private const u32 ReservedForLoops = 1024;

    private readonly Lock _sync = new();
    private readonly IAudioBackend _backend;
    private readonly ILogger<AudioPlayer> _logger;
    private readonly Dictionary<Sound, u32> _sounds = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<u32, SoundLoop> _loops = [];
    private AudioListener _listener = new(Vector3.Zero, Vector3.UnitX);
    private f32 _volume;
    private bool _muted;
    private u32 _nextLoop;

    /// <summary>Whether the mixer knows all loops, the volume and the listener as they are.</summary>
    private bool _isInSync;

    public AudioPlayer(IAudioBackend backend, AudioConfiguration configuration, ILogger<AudioPlayer> logger)
    {
        _backend = backend;
        _logger = logger;
        _volume = configuration.Volume;
        _muted = configuration.Muted;
    }

    public f32 Volume
    {
        get
        {
            using var scope = _sync.EnterScope();
            return _volume;
        }
        set
        {
            using var scope = _sync.EnterScope();
            _volume = value;
            if (Sync()) Send(VolumeCommand);
        }
    }

    public bool Muted
    {
        get
        {
            using var scope = _sync.EnterScope();
            return _muted;
        }
        set
        {
            using var scope = _sync.EnterScope();
            _muted = value;
            if (Sync()) Send(VolumeCommand);
        }
    }

    public AudioStats? Stats
    {
        get
        {
            using var scope = _sync.EnterScope();
            return _backend.Stats;
        }
    }

    public void SetListener(AudioListener listener)
    {
        using var scope = _sync.EnterScope();
        var moved = listener != _listener;
        _listener = listener;
        if (Sync() && moved) Send(ListenerCommand);
    }

    public void Play(Sound sound, f32 volume = 1, f32 pitch = 1) => Play(sound, new VoiceState(null, volume, pitch));

    public void PlayAt(Sound sound, Vector3 position, f32 volume = 1, f32 pitch = 1) =>
        Play(sound, new VoiceState(position, volume, pitch));

    public SoundLoop Loop(Sound sound, f32 volume = 1, f32 pitch = 1) =>
        Loop(sound, new VoiceState(null, volume, pitch));

    public SoundLoop LoopAt(Sound sound, Vector3 position, f32 volume = 1, f32 pitch = 1) =>
        Loop(sound, new VoiceState(position, volume, pitch));

    private void Play(Sound sound, VoiceState state)
    {
        using var scope = _sync.EnterScope();
        if (Sync() && TryGetIndex(sound, out var index))
            _backend.TrySubmit(VoiceCommand(AudioCommandKind.Play, index, 0, state), ReservedForLoops);
    }

    private SoundLoop Loop(Sound sound, VoiceState state)
    {
        using var scope = _sync.EnterScope();
        if (!TryGetIndex(sound, out var index)) return new SoundLoop(_sync, null, 0, 0, state);
        // Before it is added, or it would be sent twice.
        var isInSync = Sync();
        var loop = new SoundLoop(_sync, this, _nextLoop++, index, state);
        _loops.Add(loop.Id, loop);
        if (isInSync) Send(VoiceCommand(AudioCommandKind.Loop, index, loop.Id, state));
        return loop;
    }

    internal void LoopChanged(SoundLoop loop)
    {
        if (Sync()) Send(VoiceCommand(AudioCommandKind.Change, loop.Sound, loop.Id, loop.State));
    }

    internal void LoopStopped(SoundLoop loop)
    {
        _loops.Remove(loop.Id);
        if (Sync()) Send(new AudioCommand { Kind = AudioCommandKind.Stop, Loop = loop.Id });
    }

    private bool TryGetIndex(Sound sound, out u32 index)
    {
        if (_sounds.TryGetValue(sound, out index)) return true;
        index = (u32)_sounds.Count;
        if (!_backend.TryAddSound(index, sound))
        {
            _logger.LogError("Sound {Sound} can't be played: {Count} sounds are loaded and there is no place for more",
                sound.Name, _sounds.Count);
            return false;
        }

        _sounds.Add(sound, index);
        return true;
    }

    /// <summary>
    /// Whether commands arrive. After the backend has lost some, it first gets everything again that is still wanted.
    /// </summary>
    private bool Sync()
    {
        if (!_backend.IsRunning)
        {
            _isInSync = false;
            return false;
        }

        if (_isInSync) return true;
        _isInSync = true;
        Send(new AudioCommand { Kind = AudioCommandKind.Reset });
        Send(VolumeCommand);
        Send(ListenerCommand);
        foreach (var loop in _loops.Values)
            Send(VoiceCommand(AudioCommandKind.Loop, loop.Sound, loop.Id, loop.State));
        return _isInSync;
    }

    private void Send(in AudioCommand command)
    {
        if (_isInSync) _isInSync = _backend.TrySubmit(command, 0);
    }

    private AudioCommand VolumeCommand => new() { Kind = AudioCommandKind.Volume, Volume = _muted ? 0 : _volume };

    private AudioCommand ListenerCommand => new()
    {
        Kind = AudioCommandKind.Listener, Position = _listener.Position, Right = _listener.Right,
    };

    private static AudioCommand VoiceCommand(AudioCommandKind kind, u32 sound, u32 loop, VoiceState state) => new()
    {
        Kind = kind,
        Sound = sound,
        Loop = loop,
        InWorld = state.Position is null ? 0u : 1u,
        Position = state.Position ?? default,
        Volume = state.Volume,
        Pitch = state.Pitch,
    };
}
