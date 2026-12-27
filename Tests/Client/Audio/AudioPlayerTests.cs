using Engine.Client.Audio;
using System.Numerics;
using Engine.Client.Audio.Device;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tests.Client.Audio;

public sealed class AudioPlayerTests : IDisposable
{
    /// <summary>A mixer whose device is the test.</summary>
    private sealed class TestBackend : IAudioBackend, IDisposable
    {
        private readonly NativeMixer _mixer = new(64);

        public bool IsRunning { get; set; } = true;
        public i32 Refused { get; private set; }
        public AudioStats? Stats => null;
        public u32 Tracked => _mixer.Stats.Tracked;
        public bool TryAddSound(u32 index, Sound sound) => _mixer.TryAddSound(index, sound);

        public bool TrySubmit(in AudioCommand command, u32 keepFree)
        {
            var isTaken = _mixer.TrySubmit(command, keepFree);
            if (!isTaken) Refused++;
            return isTaken;
        }

        /// <summary>The last frame of two blocks, when all volumes have arrived.</summary>
        public Vector2 Mix()
        {
            var stereo = new f32[1024];
            _mixer.Mix(stereo, 48000);
            return new Vector2(stereo[^2], stereo[^1]);
        }

        public void Dispose() => _mixer.Dispose();
    }

    private static readonly Sound Constant =
        new("constant", 48000, [.. Enumerable.Repeat(0.25f, 48000)], range: new SoundRange(2, 100));

    private readonly TestBackend _backend = new();
    private readonly AudioPlayer _player;

    public AudioPlayerTests() =>
        _player = new AudioPlayer(_backend, new AudioConfiguration(), NullLogger<AudioPlayer>.Instance);

    public void Dispose() => _backend.Dispose();

    [Fact]
    public void LoopFollowsWhatItIsToldAndStops()
    {
        using var loop = _player.LoopAt(Constant, new Vector3(0, 0, -2));
        Assert.Equal(new Vector2(0.25f), _backend.Mix());

        loop.Position = new Vector3(2, 0, 0);
        Assert.True(_backend.Mix() is var ears && ears.Y > ears.X);

        loop.Position = null;
        loop.Volume = 0.5f;
        Assert.Equal(new Vector2(0.125f), _backend.Mix());

        loop.Stop();
        loop.Volume = 1;
        Assert.Equal(Vector2.Zero, _backend.Mix());
        Assert.True(loop.IsStopped);
    }

    [Fact]
    public void ListenerAndVolumeArrive()
    {
        _player.SetListener(new AudioListener(new Vector3(100, 0, 0), Vector3.UnitZ));
        _player.Volume = 0.5f;
        _player.PlayAt(Constant, new Vector3(102, 0, 0));
        Assert.Equal(new Vector2(0.125f), _backend.Mix());
    }

    [Fact]
    public void MutedNothingIsHeardAndLoopsAreThereAgainAfterwards()
    {
        var player = new AudioPlayer(_backend, new AudioConfiguration { Muted = true, Volume = 0.5f }, NullLogger<AudioPlayer>.Instance);
        using var loop = player.Loop(Constant);
        Assert.Equal(Vector2.Zero, _backend.Mix());

        player.Muted = false;
        Assert.Equal(new Vector2(0.125f), _backend.Mix());
        player.Muted = true;
        player.Volume = 1;
        Assert.Equal(Vector2.Zero, _backend.Mix());
        player.Muted = false;
        Assert.Equal(new Vector2(0.25f), _backend.Mix());
    }

    [Fact]
    public void WithoutDeviceOnlyLoopsAreRemembered()
    {
        _backend.IsRunning = false;
        _player.Play(Constant);
        using var loop = _player.Loop(Constant, 0.1f);
        using var stopped = _player.Loop(Constant);
        loop.Volume = 0.2f;
        stopped.Stop();
        _player.Volume = 0.5f;
        Assert.Equal(Vector2.Zero, _backend.Mix());

        _backend.IsRunning = true;
        _player.SetListener(default);

        Assert.Equal(0.25f * 0.2f * 0.5f, _backend.Mix().X, 1e-6f);
        Assert.Equal(1u, _backend.Tracked);
    }

    [Fact]
    public void StopThatFoundNoPlaceArrivesLater()
    {
        using var kept = _player.Loop(Constant, 0.1f);
        var stopped = _player.Loop(Constant);
        _backend.Mix();
        for (var i = 0; _backend.Refused == 0; i++) kept.Volume = 0.1f + i % 2 * 0.1f;
        stopped.Stop();
        kept.Volume = 0.4f;
        _backend.Mix();

        _player.SetListener(new AudioListener(Vector3.One, Vector3.UnitX));

        Assert.Equal(0.1f, _backend.Mix().X, 1e-6f);
        Assert.Equal(1u, _backend.Tracked);
    }

    [Fact]
    public void ManySoundsThatPlayOnceLeavePlaceForLoops()
    {
        for (var i = 0; i < 10_000; i++) _player.Play(Constant, 0.001f);
        using var loop = _player.Loop(Constant);
        Assert.True(_backend.Mix().X > 0.2f);
    }

    [Fact]
    public void NothingIsAllocatedWhilePlaying()
    {
        using var loop = _player.LoopAt(Constant, default);
        PlayFrame(0);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 1; i < 100; i++) PlayFrame(i);
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());

        void PlayFrame(i32 i)
        {
            _player.SetListener(new AudioListener(new Vector3(i, 0, 0), Vector3.UnitX));
            _player.PlayAt(Constant, new Vector3(0, i, 0));
            loop.Position = new Vector3(0, 0, i);
        }
    }

    [Fact]
    public async Task ThreadsMayPlayWhileOthersMix()
    {
        using var isDone = new CancellationTokenSource();
        var mixing = Task.Run(() =>
        {
            while (!isDone.IsCancellationRequested) _backend.Mix();
        }, TestContext.Current.CancellationToken);
        Parallel.For(0, 2000, i =>
        {
            using var loop = _player.LoopAt(Constant, new Vector3(i % 7, 0, 0));
            _player.PlayAt(Constant, new Vector3(0, 0, i % 50), 0.01f, 8);
            loop.Position = new Vector3(0, i % 5, 0);
        });
        isDone.Cancel();
        await mixing;

        _player.SetListener(new AudioListener(Vector3.One, Vector3.UnitX));
        for (var i = 0; i < 20; i++) _backend.Mix();
        Assert.Equal(0u, _backend.Tracked);
    }

    [Fact]
    public void SilentAudioGivesLoopsThatCanBeUsed()
    {
        IAudio audio = new NoAudio();
        using var loop = audio.LoopAt(Constant, Vector3.One);
        loop.Position = Vector3.Zero;
        Assert.Equal(Vector3.Zero, loop.Position);
        loop.Stop();
        Assert.True(loop.IsStopped);
    }
}
