using Engine.Common.Core.Networking.Rpc;
using MemoryPack;

namespace Engine.Common.Core.Assets;

/// <summary>
/// Sizes shared by both ends of a blob transfer. A receiver grants credit (bytes it will accept); a sender never
/// has more than the granted credit in flight, so the transfer systems' own send budget can't overflow.
/// </summary>
public static class AssetTransferLimits
{
    /// <summary>Largest piece: a 4096² BC7 texture with all mips (about 21.3 MiB) travels in one piece.</summary>
    public const i32 PieceBytes = 32 * 1024 * 1024;

    /// <summary>Most credit a receiver may have outstanding; senders clamp to it.</summary>
    public const i64 MaxOutstandingCredit = 64L * 1024 * 1024;

    /// <summary>Send budget of the bulk systems: the outstanding credit plus room for message framing.</summary>
    public const i64 SendBufferBytes = 96L * 1024 * 1024;
}

/// <summary>
/// Catalog queries, served by the asset server to clients, workers and tools. Replies arrive on
/// <see cref="IAssetCatalogClient"/>, matched by request id because a closure may resolve out of order.
/// </summary>
[RpcSystem("assets.catalog", 2)]
public interface IAssetCatalog : IRpcSystem
{
    /// <summary>The dependency closure of <paramref name="root"/> at <paramref name="revision"/> (0 = latest).</summary>
    void ResolveClosure(u32 requestId, AssetId root, u64 revision, AssetChannels channels);

    /// <summary>
    /// The assets of <paramref name="type"/> (<see cref="AssetType.None"/> for all) at <paramref name="revision"/>
    /// (0 = latest), answered with <see cref="IAssetCatalogClient.Assets"/>. For tools: the editor's level and prefab
    /// lists.
    /// </summary>
    void ListAssets(u32 requestId, u64 revision, AssetType type);

    /// <summary>Whether to receive <see cref="IAssetCatalogClient.RevisionPublished"/> for every new revision.</summary>
    void FollowRevisions(bool follow);
}

[RpcSystem("assets.catalog.client", 2)]
public interface IAssetCatalogClient : IRpcSystem
{
    void Closure(u32 requestId, AssetClosure closure);

    /// <param name="revision">The revision listed; the one asked for, or the latest for 0.</param>
    void Assets(u32 requestId, u64 revision, AssetSummary[] assets);

    /// <summary>A closure or listing failed: the root or the revision is unknown.</summary>
    void Failed(u32 requestId, string reason);

    void RevisionPublished(u64 revision, ReadOnlySpan<AssetId> changed);

    /// <summary>Blobs the server suggests preloading; the client asks for those it lacks with <see cref="IAssetTransfer.Want"/>.</summary>
    void Offer(ReadOnlySpan<BlobHash> blobs);
}

/// <summary>Blob downloads: what the client wants, in order, and how much data it accepts.</summary>
[RpcSystem("assets.transfer", 1)]
public interface IAssetTransfer : IRpcSystem
{
    /// <summary>Queues blobs; they are sent in the order wanted. A blob already queued keeps its place.</summary>
    void Want(ReadOnlySpan<BlobHash> blobs);

    void Cancel(ReadOnlySpan<BlobHash> blobs);

    /// <summary>Adds to the bytes the server may send; see <see cref="AssetTransferLimits"/>.</summary>
    void Credit(u64 bytes);
}

[RpcSystem("assets.transfer.client", 1, SendBufferBytes = AssetTransferLimits.SendBufferBytes)]
public interface IAssetTransferClient : IRpcSystem
{
    /// <summary>Bytes <paramref name="offset"/>.. of a blob; pieces of one blob arrive in order.</summary>
    void Piece(BlobHash blob, u64 offset, u64 totalSize, ReadOnlySpan<u8> data);

    /// <summary>The store doesn't have this blob.</summary>
    void Missing(BlobHash blob);
}

/// <summary>
/// Publishing a new revision; Management only. The editor sends the change, the server answers with the blobs it
/// lacks and credit to upload them, and the revision exists once every blob arrived and checked out.
/// </summary>
[RpcSystem("assets.publish", 1, SendBufferBytes = AssetTransferLimits.SendBufferBytes)]
public interface IAssetPublish : IRpcSystem
{
    /// <summary>
    /// Adds or replaces <paramref name="upserts"/> and removes <paramref name="removals"/> on top of
    /// <paramref name="baseRevision"/>; rejected if that is no longer the latest. One publish per connection at a time.
    /// </summary>
    void Publish(u32 requestId, u64 baseRevision, AssetEntry[] upserts, ReadOnlySpan<AssetId> removals);

    /// <summary>Bytes of a blob the server asked for; pieces of one blob in order, within the granted credit.</summary>
    void Piece(BlobHash blob, u64 offset, u64 totalSize, ReadOnlySpan<u8> data);
}

[RpcSystem("assets.publish.client", 1)]
public interface IAssetPublishClient : IRpcSystem
{
    void NeedBlobs(u32 requestId, ReadOnlySpan<BlobHash> blobs);

    /// <summary>Adds to the bytes the editor may upload.</summary>
    void Credit(u64 bytes);

    void Published(u32 requestId, u64 revision);
    void Rejected(u32 requestId, string reason);
}

/// <summary>One entry of <see cref="IAssetCatalog.ListAssets"/>.</summary>
/// <param name="Name">The entry's readable name; for levels and prefabs the key they were cooked with.</param>
[MemoryPackable]
public readonly partial record struct AssetSummary(AssetId Id, AssetType Type, string Name);
