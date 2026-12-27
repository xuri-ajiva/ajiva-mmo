namespace Engine.Common.Core.Assets;

/// <summary>Told when the catalog moves to a new revision, while registered with <see cref="IAssetSource.Follow"/>.</summary>
public interface IAssetRevisionListener
{
    /// <summary>
    /// Called on a network thread, so hand longer work to another one. A call can overlap the one before it.
    /// </summary>
    /// <param name="revision">The new revision; 0 when only a lookup of the latest one can tell.</param>
    /// <param name="changed">
    /// The assets added, replaced or removed, perhaps with the same content as before. <c>null</c> after connecting:
    /// anything may have changed meanwhile.
    /// </param>
    void OnRevision(u64 revision, IReadOnlySet<AssetId>? changed);
}
