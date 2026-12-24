using Client.Editor.Workspace;
using Server.Common.Assets.Cooking;
using Xunit;

namespace Client.Editor.Tests;

public sealed class EditorPathsTests
{
    [Fact]
    public void A_project_is_the_folder_with_its_file_and_not_one_above_or_below()
    {
        using var folder = new TemporaryFolder();
        var game = Path.Combine(folder.Path, "Game");
        var levels = Path.Combine(game, "Levels");
        Directory.CreateDirectory(levels);
        File.WriteAllText(Path.Combine(game, AssetProject.FileName), """{ "name": "game" }""");

        var project = EditorPaths.ProjectIn(game);
        Assert.Equal(("game", Path.GetFullPath(game)), (project.Name, project.RootDirectory));
        Assert.Throws<InvalidOperationException>(() => EditorPaths.ProjectIn(levels));
        Assert.Throws<InvalidOperationException>(() => EditorPaths.ProjectIn(folder.Path));
    }

    [Fact]
    public void Without_a_game_the_engines_own_project_is_open()
    {
        Assert.Equal("mmo", EditorPaths.ProjectName());
        Assert.Equal("resources", Path.GetFileName(EditorPaths.FindResourcesRoot()));
    }
}
