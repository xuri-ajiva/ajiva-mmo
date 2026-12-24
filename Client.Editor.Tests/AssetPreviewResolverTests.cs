using Client.Editor.Assets;
using Client.Editor.Workspace;
using Client.Renderer.Resources;
using Common.Assets;
using Microsoft.Extensions.Logging.Abstractions;
using Server.Common.Assets.Cooking;
using Xunit;

namespace Client.Editor.Tests;

public sealed class AssetPreviewResolverTests
{
    [Fact]
    public void Resolves_32hex_catalog_ids_model_parts_and_level_aliases()
    {
        // Direct 32-hex AssetId round-trips identically.
        var direct = AssetId.FromKey("props/cube/mesh/0/Cube");
        Assert.Equal(direct, AssetPreviewResolver.Resolve(direct.ToString()));

        // Relative model part in a prefab under Client/resources/Props/.
        var resourcesRoot = EditorPaths.FindResourcesRoot();
        var prefabPath = Path.Combine(resourcesRoot, "Props", "rotating-box.prefab.json");
        Assert.Equal(AssetId.FromKey("props/cube/mesh/0/Cube"),
            AssetPreviewResolver.Resolve("cube.obj#mesh/Cube", prefabPath));
        Assert.Equal(AssetId.FromKey("props/cube/material/Crate"),
            AssetPreviewResolver.Resolve("cube.obj#material/Crate", prefabPath));

        // @alias in a level under Client/resources/Levels/.
        var levelPath = Path.Combine(resourcesRoot, "Levels", "physics-test.level.json");
        var aliases = new Dictionary<string, string>
        {
            ["cube"] = "../Props/cube.obj",
            ["shapes"] = "../Props/shapes.obj",
        };
        Assert.Equal(AssetId.FromKey("props/cube/mesh/0/Cube"),
            AssetPreviewResolver.Resolve("@cube#mesh/Cube", levelPath, aliases));
        Assert.Equal(AssetId.FromKey("props/shapes/material/Stone"),
            AssetPreviewResolver.Resolve("@shapes#material/Stone", levelPath, aliases));
    }

    /// <summary>A shape's parts can have material files, which are cooked under their own names.</summary>
    [Theory]
    [InlineData("Props/Roadside/beech.shape.json")]
    [InlineData("Props/Roadside/reflector-post.shape.json")]
    [InlineData("Props/Roadside/country-road.shape.json")]
    public void The_materials_of_a_shape_are_those_it_is_cooked_with(string shape)
    {
        var root = EditorPaths.FindResourcesRoot();
        var path = Path.Combine(root, shape);
        var session = new CookSession(new MemoryBlobStore());
        var cooked = new ModelSources(session, new SourceFiles(root), null, new ModelCookOptions("", SceneVertex.Layout, Textures: new TextureCookOptions(Bc7UberLevel: 0, MaxResolution: 16)),
            NullLogger.Instance).CookModel(path);

        Assert.NotEmpty(cooked.Materials);
        Assert.All(cooked.Materials, material =>
            Assert.Equal(material.Value, AssetPreviewResolver.Resolve($"{Path.GetFileName(path)}#material/{material.Key}", path,
                catalogContains: id => session.Entries.Any(entry => entry.Id == id))));
    }

    [Fact]
    public void A_mesh_far_back_in_a_big_model_is_found_by_its_name()
    {
        var prefab = Path.Combine(EditorPaths.FindResourcesRoot(), "Props", "tree.prefab.json");
        var leaves = AssetId.FromKey("sponzaatrium/sponza/mesh/278/sponza_278");
        Assert.Equal(leaves, AssetPreviewResolver.Resolve("../SponzaAtrium/sponza.obj#mesh/sponza_278", prefab, catalogContains: id => id == leaves));
    }

    [Fact]
    public void A_clip_of_a_model_is_found_by_its_name()
    {
        var prefab = Path.Combine(EditorPaths.FindResourcesRoot(), "Props", "tree.prefab.json");
        var wave = AssetId.FromKey("resources/props/articulated-figure/animation/1/Wave");
        Assert.Equal(wave, AssetPreviewResolver.Resolve("articulated-figure.gltf#animation/Wave", prefab, catalogContains: id => id == wave));
    }

    [Fact]
    public void Probes_catalog_for_multimesh_indices_and_project_root_prefixes()
    {
        var resourcesRoot = EditorPaths.FindResourcesRoot();
        var levelPath = Path.Combine(resourcesRoot, "Levels", "temple-courtyard.level.json");
        var aliases = new Dictionary<string, string>
        {
            ["temple"] = "../Temple/TempleModel.glb",
            ["shapes"] = "../Props/shapes.obj",
            ["lamp"] = "../Props/lamp-post.prefab.json",
        };

        // Simulate a catalog cooked from Client/resources (ModelSources prefix "resources/...").
        var pillarId = AssetId.FromKey("resources/props/shapes/mesh/2/Pillar");
        var templeLevelId = AssetId.FromKey("resources/temple/templemodel/level");
        HashSet<AssetId> catalog = [pillarId, templeLevelId];

        Assert.Equal(pillarId,
            AssetPreviewResolver.Resolve("@shapes#mesh/Pillar", levelPath, aliases, catalog.Contains));
        Assert.Equal("resources/temple/templemodel",
            AssetPreviewResolver.ResolveModelKeyPrefix("@temple", levelPath, aliases, catalog.Contains));

        var lampPath = AssetPreviewResolver.ResolveFilePath("@lamp", levelPath, aliases);
        Assert.Equal(Path.GetFullPath(Path.Combine(resourcesRoot, "Props", "lamp-post.prefab.json")), lampPath);
    }

    [Fact]
    public void Preserves_trailing_whitespace_in_mesh_names_and_resolves_unsaved_prefab_filenames()
    {
        var resourcesRoot = EditorPaths.FindResourcesRoot();
        var prefabPath = Path.Combine(resourcesRoot, "Props", "dragon.prefab.json");

        // OBJ group "g root " produces mesh name "root " with a trailing space.
        Assert.Equal(AssetId.FromKey("props/dragon/mesh/0/root "),
            AssetPreviewResolver.Resolve("Props/dragon.obj#mesh/root ", prefabPath));
        Assert.Equal(AssetId.FromKey("props/shapes/mesh/0/Pillar"),
            AssetPreviewResolver.Resolve("shapes.obj#mesh/Pillar", documentFilePath: null));
    }
}
