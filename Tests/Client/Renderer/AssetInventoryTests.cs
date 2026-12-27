using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Assets;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class AssetInventoryTests
{
    private static readonly AssetBlob Render = new(AssetChannels.Render, SceneVertex.Layout.Hash,
        BlobHash.Compute([1]), 100);
    private static readonly AssetBlob Detail = new(AssetChannels.Render, MeshBlobHeader.DetailVariant(SceneVertex.Layout.Hash),
        BlobHash.Compute([4]), 900);
    private static readonly AssetBlob Collision = new(AssetChannels.Collision, 0, BlobHash.Compute([2]), 20);
    private static readonly AssetBlob Logic = new(AssetChannels.Logic, 0, BlobHash.Compute([3]), 5);

    private static AssetStatus Status(AssetBlob[] blobs, BlobHash[]? loaded = null, BlobHash[]? downloading = null,
        BlobHash[]? cached = null) =>
        AssetInventory.StatusOf(new AssetEntry(AssetId.FromKey("a"), AssetType.Mesh, "a", blobs, []),
            new HashSet<BlobHash>(loaded ?? []), new HashSet<BlobHash>(downloading ?? []), (cached ?? []).Contains);

    [Fact]
    public void An_asset_is_as_available_as_the_blobs_the_renderer_draws()
    {
        AssetBlob[] mesh = [Render, Collision];

        Assert.Equal(new AssetStatus(AssetAvailability.Remote, 100), Status(mesh));
        Assert.Equal(new AssetStatus(AssetAvailability.Remote, 100), Status(mesh, cached: [Collision.Hash]));
        Assert.Equal(new AssetStatus(AssetAvailability.Downloading, 100), Status(mesh, downloading: [Render.Hash]));
        Assert.Equal(new AssetStatus(AssetAvailability.Cached, 100), Status(mesh, cached: [Render.Hash]));
        Assert.Equal(new AssetStatus(AssetAvailability.Loaded, 100), Status(mesh, [Render.Hash], cached: [Render.Hash]));
    }

    [Fact]
    public void The_finest_detail_of_a_mesh_counts_too()
    {
        AssetBlob[] mesh = [Render, Detail, Collision];

        Assert.Equal(new AssetStatus(AssetAvailability.Remote, 1000), Status(mesh, cached: [Render.Hash]));
        Assert.Equal(new AssetStatus(AssetAvailability.Cached, 1000), Status(mesh, cached: [Render.Hash, Detail.Hash]));
        Assert.Equal(new AssetStatus(AssetAvailability.Loaded, 1000), Status(mesh, [Render.Hash]));
    }

    [Fact]
    public void An_asset_the_renderer_never_draws_needs_all_its_blobs()
    {
        AssetBlob[] prefab = [Logic, Collision];

        Assert.Equal(new AssetStatus(AssetAvailability.Remote, 25), Status(prefab, cached: [Logic.Hash]));
        Assert.Equal(new AssetStatus(AssetAvailability.Cached, 25), Status(prefab, cached: [Logic.Hash, Collision.Hash]));
    }
}
