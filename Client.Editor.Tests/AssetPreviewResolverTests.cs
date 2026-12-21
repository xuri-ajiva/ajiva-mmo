using Client.Editor.Assets;
using Client.Editor.Workspace;
using Common.Assets;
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
}
