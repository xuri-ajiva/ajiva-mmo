namespace Engine.Common.Core.Assets;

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

    /// <summary>Resolves the closure without downloading its blobs yet, so callers can pipeline fetches with GPU uploads.</summary>
    Task<AssetClosure> ResolveAsync(AssetId root, u64 revision, AssetChannels channels,
        CancellationToken token = default) => LoadAsync(root, revision, channels, null, token);

    /// <summary>Ensures every blob in <paramref name="blobs"/> is present in <see cref="Blobs"/>.</summary>
    Task FetchAsync(IEnumerable<BlobHash> blobs, CancellationToken token = default) => Task.CompletedTask;

    /// <summary>
    /// Says that a blob isn't needed soon, so that it needn't take up memory: <see cref="FetchAsync"/> gets it again.
    /// </summary>
    void Release(BlobHash blob) { }

    /// <summary>
    /// Tells <paramref name="listener"/> about every new revision from now on, until <see cref="Unfollow"/>. A call
    /// already running can still arrive after that.
    /// </summary>
    void Follow(IAssetRevisionListener listener);

    void Unfollow(IAssetRevisionListener listener);
}
