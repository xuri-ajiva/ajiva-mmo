using Engine.Client.Audio;
using Engine.Client.Core.Game;
using Engine.Common.Core.Assets;
using Microsoft.Extensions.Logging.Abstractions;
using Engine.Server.Core.Assets.Cooking;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class SoundAssetsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ajiva-sounds-").FullName;
    private readonly Source _source = new();
    private readonly SoundAssets _sounds;

    public SoundAssetsTests() => _sounds = new SoundAssets(NullLogger<SoundAssets>.Instance, _source);

    public void Dispose()
    {
        _sounds.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void Without_assets_there_are_no_sounds()
    {
        using var sounds = new SoundAssets(NullLogger<SoundAssets>.Instance);
        Assert.Null(sounds.Get(AssetId.FromKey("any/sound")));
    }

    [Fact]
    public async Task A_cooked_sound_is_loaded_and_follows_new_revisions()
    {
        File.WriteAllText(Path.Combine(_folder, "shot.sound.json"), """{ "near": 5, "far": 250 }""");
        var id = Publish(0.5f);
        Assert.Null(_sounds.Get(id));
        var first = await UntilAsync(id, sound => sound is not null);
        Assert.Equal(("shot", 48000, 4, false, new SoundRange(5, 250)),
            (first!.Name, first.SampleRate, first.Frames, first.IsStereo, first.Range));

        // The mixer never forgets a sound, so one without a change must not come as a new one.
        var loads = _source.Loads;
        Publish(0.5f);
        while (_source.Loads == loads) await Task.Delay(5, TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Same(first, _sounds.Get(id));

        Publish(0.25f);
        await UntilAsync(id, sound => !ReferenceEquals(sound, first));
    }

    [Fact]
    public async Task A_sound_that_is_missing_is_found_once_it_is_published()
    {
        var id = SoundCooker.IdOf(Path.GetFileName(_folder), "shot.wav");
        _sounds.Preload(id);
        while (_source.Loads == 0) await Task.Delay(5, TestContext.Current.CancellationToken);
        Assert.Null(_sounds.Get(id));

        Assert.Equal(id, Publish(0.5f));
        await UntilAsync(id, sound => sound is not null);
    }

    private AssetId Publish(float volume)
    {
        var wav = Path.Combine(_folder, "shot.wav");
        File.WriteAllBytes(wav, WavFile.Write([volume, 0, -volume, 0], 48000, 1));
        var session = new CookSession(_source.Blobs);
        var id = new SoundCooker(session, new SourceFiles(_folder)).Cook(wav);
        _source.Publish(session);
        return id;
    }

    private async Task<Sound?> UntilAsync(AssetId id, Func<Sound?, bool> isExpected)
    {
        for (var i = 0; i < 1000; i++)
        {
            if (_sounds.Get(id) is var sound && isExpected(sound)) return sound;
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        Assert.Fail("The sound didn't arrive.");
        return null;
    }

    private sealed class Source : IAssetSource
    {
        private volatile AssetCatalog? _catalog;
        private IAssetRevisionListener? _follower;
        private int _loads;

        public IBlobStore Blobs { get; } = new MemoryBlobStore();
        public int Loads => Volatile.Read(ref _loads);

        public void Publish(CookSession session)
        {
            var catalog = session.BuildCatalog(_catalog);
            _catalog = catalog;
            _follower?.OnRevision(catalog.Revision, session.Entries.Select(entry => entry.Id).ToHashSet());
        }

        public Task<AssetClosure> LoadAsync(AssetId root, ulong revision, AssetChannels channels,
            Func<AssetBlob, bool>? select = null, CancellationToken token = default)
        {
            var catalog = _catalog;
            Interlocked.Increment(ref _loads);
            return catalog is not null && catalog.TryGet(root, out _)
                ? Task.FromResult(catalog.ResolveClosure(root, channels))
                : Task.FromException<AssetClosure>(new AssetLoadException($"{root} is not cooked."));
        }

        public void Follow(IAssetRevisionListener listener) => _follower = listener;
        public void Unfollow(IAssetRevisionListener listener) => _follower = null;
    }
}
