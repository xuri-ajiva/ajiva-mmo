using Engine.Common.Core.Assets;

namespace Engine.Server.Core.Assets.Cooking;

/// <summary>
/// Publishes what was cooked over the process's asset connection, each session on top of the latest revision. Sessions
/// published at the same time take turns. Thread-safe.
/// </summary>
public sealed class SessionPublisher(AssetClient assets, AssetPublisher publisher)
{
    private readonly SemaphoreSlim _turn = new(1, 1);

    public bool CanPublish => publisher.CanPublish;

    /// <param name="session">Cooked into a store that still holds its blobs.</param>
    /// <returns>The new revision.</returns>
    /// <exception cref="AssetPublishException">There is no connection, or the server rejected it.</exception>
    public async Task<u64> PublishAsync(CookSession session, CancellationToken token = default)
    {
        await _turn.WaitAsync(token);
        try
        {
            // Listing would wait for a connection; a publish that arrives minutes later is not what was asked for.
            if (!CanPublish)
                throw new AssetPublishException("There is no connection to the asset server to publish over.");
            var latest = await assets.ListAsync(AssetType.ShaderSet, token: token);
            return await publisher.PublishAsync(latest.Revision, [.. session.Entries], [], session.Store, token);
        }
        finally
        {
            _turn.Release();
        }
    }
}
