using Engine.Common.Core.Assets;
using MemoryPack;
using Xunit;

namespace Tests.Common.Assets;

public sealed class AssetCatalogTests
{
    private static AssetBlob Blob(AssetChannels channel, u8 seed) =>
        new(channel, 0, BlobHash.Compute([seed]), 1);

    private static AssetEntry Entry(string name, AssetType type, AssetBlob[] blobs, params AssetDependency[] dependencies) =>
        new(AssetId.New(), type, name, blobs, dependencies);

    /// <summary>
    /// level -> prefab (Render | Collision | Logic) -> mesh (Render | Collision) and material (Render) -> texture (Render).
    /// The texture blob is shared with the material to check that the closure lists a hash once.
    /// </summary>
    private sealed class Sample
    {
        public readonly AssetEntry Texture = Entry("texture", AssetType.Texture, [Blob(AssetChannels.Render, 1)]);
        public readonly AssetEntry Mesh;
        public readonly AssetEntry Material;
        public readonly AssetEntry Prefab;
        public readonly AssetEntry Level;
        public readonly AssetCatalog Catalog;

        public Sample()
        {
            Mesh = Entry("mesh", AssetType.Mesh, [Blob(AssetChannels.Render, 2), Blob(AssetChannels.Collision, 3)]);
            Material = Entry("material", AssetType.Material, [Blob(AssetChannels.Render, 1)],
                new AssetDependency(Texture.Id, AssetChannels.Render));
            Prefab = Entry("prefab", AssetType.Prefab, [Blob(AssetChannels.Logic, 4)],
                new AssetDependency(Mesh.Id, AssetChannels.Render | AssetChannels.Collision),
                new AssetDependency(Material.Id, AssetChannels.Render));
            Level = Entry("level", AssetType.Level, [Blob(AssetChannels.Logic, 5)],
                new AssetDependency(Prefab.Id, AssetChannels.Render | AssetChannels.Collision | AssetChannels.Logic));
            Catalog = new AssetCatalog(7, [Level, Prefab, Material, Mesh, Texture]);
        }
    }

    [Fact]
    public void A_render_closure_lists_dependencies_first_with_render_blobs_only()
    {
        var sample = new Sample();

        var closure = sample.Catalog.ResolveClosure(sample.Level.Id, AssetChannels.Render);

        Assert.Equal(7u, closure.Revision);
        Assert.Equal(["mesh", "texture", "material", "prefab", "level"], closure.Assets.Select(a => a.Name));
        Assert.All(closure.Assets.SelectMany(a => a.Blobs), b => Assert.Equal(AssetChannels.Render, b.Channel));
        Assert.Equal(2, closure.Blobs.Count());
    }

    [Fact]
    public void A_worker_closure_skips_assets_only_needed_for_rendering()
    {
        var sample = new Sample();

        var closure = sample.Catalog.ResolveClosure(sample.Level.Id, AssetChannels.Collision | AssetChannels.Logic);

        Assert.Equal(["mesh", "prefab", "level"], closure.Assets.Select(a => a.Name));
        Assert.Equal([AssetChannels.Collision], closure.Assets[0].Blobs.Select(b => b.Channel));
        Assert.DoesNotContain(closure.Assets[1].Dependencies, d => d.Id == sample.Material.Id);
    }

    [Fact]
    public void The_root_is_included_even_without_matching_blobs()
    {
        var sample = new Sample();

        var closure = sample.Catalog.ResolveClosure(sample.Level.Id, AssetChannels.Audio);

        var only = Assert.Single(closure.Assets);
        Assert.Equal(sample.Level.Id, only.Id);
        Assert.Empty(only.Blobs);
    }

    [Fact]
    public void A_closure_is_affected_by_its_own_assets_and_by_unknown_changes()
    {
        var sample = new Sample();
        var closure = sample.Catalog.ResolveClosure(sample.Material.Id, AssetChannels.Render);

        Assert.True(closure.IsAffectedBy(new HashSet<AssetId> { AssetId.New(), sample.Texture.Id }));
        Assert.False(closure.IsAffectedBy(new HashSet<AssetId> { sample.Mesh.Id }));
        Assert.True(closure.IsAffectedBy(null));
    }

    [Fact]
    public void Closures_have_the_same_content_until_a_blob_or_dependency_they_contain_changes()
    {
        var sample = new Sample();
        var closure = sample.Catalog.ResolveClosure(sample.Level.Id, AssetChannels.Render);

        Assert.True(closure.HasSameContent(Next(sample.Mesh)));
        // Only workers get the collision blob, so a render closure stays the same.
        Assert.True(closure.HasSameContent(Next(sample.Mesh with
        {
            Blobs = [sample.Mesh.Blobs[0], Blob(AssetChannels.Collision, 9)],
        })));
        Assert.False(closure.HasSameContent(Next(sample.Mesh with { Blobs = [Blob(AssetChannels.Render, 9)] })));
        Assert.False(closure.HasSameContent(Next(sample.Material with { Dependencies = [] })));

        AssetClosure Next(AssetEntry changed) =>
            new AssetCatalog(8, [.. sample.Catalog.Entries.Where(entry => entry.Id != changed.Id), changed])
                .ResolveClosure(sample.Level.Id, AssetChannels.Render);
    }

    [Fact]
    public void An_unknown_root_is_reported()
    {
        var sample = new Sample();

        Assert.Throws<KeyNotFoundException>(() => sample.Catalog.ResolveClosure(AssetId.New(), AssetChannels.All));
    }

    [Fact]
    public void A_missing_dependency_is_rejected()
    {
        var orphan = Entry("orphan", AssetType.Material, [], new AssetDependency(AssetId.New(), AssetChannels.Render));

        var error = Assert.Throws<InvalidDataException>(() => new AssetCatalog(1, [orphan]));
        Assert.Contains("not in the catalog", error.Message);
    }

    [Fact]
    public void A_dependency_cycle_is_rejected()
    {
        var a = AssetId.New();
        var b = AssetId.New();
        AssetEntry[] entries =
        [
            new(a, AssetType.Prefab, "a", [], [new AssetDependency(b, AssetChannels.Logic)]),
            new(b, AssetType.Prefab, "b", [], [new AssetDependency(a, AssetChannels.Logic)]),
        ];

        var error = Assert.Throws<InvalidDataException>(() => new AssetCatalog(1, entries));
        Assert.Contains("cycle", error.Message);
    }

    [Fact]
    public void Duplicate_and_empty_ids_are_rejected()
    {
        var entry = Entry("x", AssetType.Texture, []);

        Assert.Throws<InvalidDataException>(() => new AssetCatalog(1, [entry, entry with { Name = "y" }]));
        Assert.Throws<InvalidDataException>(() => new AssetCatalog(1, [entry with { Id = default }]));
    }

    [Fact]
    public void Catalog_and_closure_survive_memorypack()
    {
        var sample = new Sample();

        var catalog = MemoryPackSerializer.Deserialize<AssetCatalog>(MemoryPackSerializer.Serialize(sample.Catalog))!;
        Assert.Equal(sample.Catalog.Revision, catalog.Revision);
        Assert.True(catalog.TryGet(sample.Material.Id, out var material));
        Assert.Equal(sample.Material.Blobs, material.Blobs);
        Assert.Equal(sample.Material.Dependencies, material.Dependencies);

        var closure = catalog.ResolveClosure(sample.Level.Id, AssetChannels.Render);
        var copy = MemoryPackSerializer.Deserialize<AssetClosure>(MemoryPackSerializer.Serialize(closure))!;
        Assert.Equal(closure.Assets.Select(a => a.Id), copy.Assets.Select(a => a.Id));
        Assert.Equal(closure.Blobs, copy.Blobs);
    }
}
