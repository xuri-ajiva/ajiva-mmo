using Engine.Editor.Assets;
using Engine.Editor.Documents;
using Engine.Editor.Workspace;
using Engine.Client.Renderer.Resources;
using Engine.Common.Core.Assets;
using Microsoft.Extensions.Logging.Abstractions;
using Engine.Server.Core.Assets.Cooking;
using Xunit;

namespace Tests.Editor;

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
        var expected = Path.Combine(EditorPaths.FindContentRoot(), dropped.Replace('/', Path.DirectorySeparatorChar));
        foreach (var document in (string?[])[PreviewKit.LevelPath, null])
        {
            var reference = DroppedAsset.ReferenceFrom(document, "Levels", dropped);
            Assert.Equal(expected, AssetPreviewResolver.ResolveFilePath(reference, PreviewKit.LevelPath));
        }
    }

    [Theory]
    [InlineData("Props/shapes.obj", AssetType.Mesh, "mesh/{0}/Orb", "Orb")]
    [InlineData("Props/shapes.obj", AssetType.Material, "material/Brass", "Brass")]
    [InlineData("Temple/temple-stone.material.json", AssetType.Material, null, "temple-stone")]
    public void An_asset_of_the_catalog_is_written_down_as_the_file_it_was_cooked_from(string file, AssetType type, string? part, string name)
    {
        var resources = EditorPaths.FindContentRoot();
        var session = new CookSession(new MemoryBlobStore());
        var models = new ModelSources(session, new SourceFiles(resources), null, new ModelCookOptions("", SceneVertex.Layout), NullLogger.Instance);
        var path = Path.Combine(resources, file);
        if (type == AssetType.Mesh) part = string.Format(part!, models.CookModel(path).Meshes.Index().First(mesh => mesh.Item.Name == name).Index);
        var id = part is null ? models.CookMaterial(path, null) : models.Resolve(path, part);

        Assert.Equal(part is null ? file : $"{file}#{part}", DroppedAsset.FileOf(id.ToString(), type, _ => name));
        Assert.Equal(Published.ToString(), DroppedAsset.FileOf(Published.ToString(), type, _ => name));
    }
}
