using Client.Editor.Assets;
using Client.Editor.Documents;
using Client.Editor.Workspace;
using Common.Assets;
using Xunit;

namespace Client.Editor.Tests;

public sealed class DroppedAssetTests
{
    private static readonly AssetId Published = AssetId.FromKey("testing/prefab");
    private readonly LevelDocument _level = LevelDocument.Parse("""{ "assets": { "crates": "../Props/crate-stack.prefab.json" } }""", PreviewKit.LevelPath);

    private string Drop(string dropped) => DroppedAsset.ThroughAlias(_level,
        DroppedAsset.ReferenceFrom(_level.FilePath, "Levels", dropped), id => id == Published ? "testing" : null);

    [Fact]
    public void What_is_dropped_on_a_level_joins_its_assets_once()
    {
        Assert.Equal("@crates", Drop("Props/crate-stack.prefab.json"));
        Assert.Equal("@pillar", Drop("Props/pillar.prefab.json"));
        Assert.Equal("../Props/pillar.prefab.json", _level.Assets["pillar"]);
        Assert.Equal("@pillar", Drop("Props/pillar.prefab.json"));
        Assert.Equal("@testing", Drop(Published.ToString()));
        Assert.Equal(Published.ToString(), _level.Assets["testing"]);
        Assert.Equal("@shapes#mesh/Orb", Drop("Props/shapes.obj#mesh/Orb"));
        Assert.Equal("@glow", Drop("Materials/glow.material.json"));
        Assert.Equal(5, _level.Assets.Count);
    }

    [Fact]
    public void Another_file_of_the_same_name_gets_an_alias_of_its_own()
    {
        _level.Preload["cube"] = "../Props/cube.obj";
        Assert.Equal("@cube-2", Drop("Elsewhere/cube.obj"));
    }

    [Theory]
    [InlineData("Props/pillar.prefab.json")]
    [InlineData("Props/cube.obj")]
    public void A_dropped_file_is_found_from_a_document_with_or_without_a_file(string dropped)
    {
        var expected = Path.Combine(EditorPaths.FindResourcesRoot(), dropped.Replace('/', Path.DirectorySeparatorChar));
        foreach (var document in (string?[])[PreviewKit.LevelPath, null])
        {
            var reference = DroppedAsset.ReferenceFrom(document, "Levels", dropped);
            Assert.Equal(expected, AssetPreviewResolver.ResolveFilePath(reference, PreviewKit.LevelPath));
        }
    }
}
