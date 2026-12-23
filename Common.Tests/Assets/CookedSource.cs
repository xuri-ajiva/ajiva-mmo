using Common.Assets;
using Server.Common.Assets.Cooking;

namespace Common.Tests.Assets;

/// <summary>What a session cooked, as loaders get it.</summary>
internal sealed class CookedSource(IBlobStore store, AssetCatalog catalog) : IAssetSource
{
    public CookedSource(CookSession session) : this(session.Store, session.BuildCatalog(null)) { }

    public IBlobStore Blobs => store;

    public Task<AssetClosure> LoadAsync(AssetId root, u64 revision, AssetChannels channels,
        Func<AssetBlob, bool>? select = null, CancellationToken token = default) =>
        catalog.TryGet(root, out _)
            ? Task.FromResult(catalog.ResolveClosure(root, channels))
            : Task.FromException<AssetClosure>(new AssetLoadException($"{root} is not cooked."));

    public void Follow(IAssetRevisionListener listener) { }
    public void Unfollow(IAssetRevisionListener listener) { }
}
