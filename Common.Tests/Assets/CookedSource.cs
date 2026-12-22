using Common.Assets;
using Server.Common.Assets.Cooking;

namespace Common.Tests.Assets;

/// <summary>What a session cooked, as loaders get it.</summary>
internal sealed class CookedSource(CookSession session) : IAssetSource
{
    private readonly AssetCatalog _catalog = session.BuildCatalog(null);

    public IBlobStore Blobs => session.Store;

    public Task<AssetClosure> LoadAsync(AssetId root, u64 revision, AssetChannels channels,
        Func<AssetBlob, bool>? select = null, CancellationToken token = default) =>
        _catalog.TryGet(root, out _)
            ? Task.FromResult(_catalog.ResolveClosure(root, channels))
            : Task.FromException<AssetClosure>(new AssetLoadException($"{root} is not cooked."));

    public void Follow(IAssetRevisionListener listener) { }
    public void Unfollow(IAssetRevisionListener listener) { }
}
