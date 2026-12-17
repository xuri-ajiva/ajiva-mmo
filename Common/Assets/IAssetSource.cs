namespace Common.Assets;

/// <summary>
/// Where consumers (the renderer, later the worker's systems) get cooked assets from, without knowing whether they
/// come from an asset server, a local store or a test. <see cref="AssetClient"/> is the networked one.
/// </summary>
public interface IAssetSource
{
    /// <summary>Blobs of every closure loaded through <see cref="LoadAsync"/>.</summary>
    IBlobStore Blobs { get; }

    /// <summary>
    /// The closure of <paramref name="root"/> at <paramref name="revision"/> (0 = latest), once every blob that
    /// <paramref name="select"/> accepts (all by default) is in <see cref="Blobs"/>.
    /// </summary>
    /// <exception cref="AssetLoadException">The root or one of the blobs can't be loaded.</exception>
    Task<AssetClosure> LoadAsync(AssetId root, u64 revision, AssetChannels channels,
        Func<AssetBlob, bool>? select = null, CancellationToken token = default);

    /// <summary>
    /// Tells <paramref name="listener"/> about every new revision from now on, until <see cref="Unfollow"/>. A call
    /// already running can still arrive after that.
    /// </summary>
    void Follow(IAssetRevisionListener listener);

    void Unfollow(IAssetRevisionListener listener);
}
