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
        Assert.Throws<InvalidDataException>(() => EditorPaths.ProjectIn(levels));
        Assert.Throws<InvalidDataException>(() => EditorPaths.ProjectIn(folder.Path));
    }

    [Fact]
    public void Projects_are_found_with_the_engines_first_and_not_in_what_a_build_copied()
    {
        var projects = EditorPaths.FindProjects();
        Assert.Equal(EditorPaths.FindResourcesRoot(), projects[0]);
        Assert.Contains(projects, folder => folder.Replace('\\', '/').EndsWith("Games/AimArena/Content"));

        using var repository = new TemporaryFolder();
        foreach (var place in (string[])["Games/A/Content", "Games/bin/Content", ".hidden", "a/b/c/d"])
        {
            Directory.CreateDirectory(Path.Combine(repository.Path, place));
            File.WriteAllText(Path.Combine(repository.Path, place, AssetProject.FileName), "{}");
        }

        Assert.Equal([Path.Combine(repository.Path, "Games", "A", "Content")], EditorPaths.ProjectsUnder(repository.Path));
    }

    [Fact]
    public void A_folder_can_be_given_from_the_repository_and_names_its_game()
    {
        var project = EditorPaths.ProjectIn("Games/AimArena/Content");
        Assert.Equal("aim-arena", project.Name);
        Assert.Equal("AimArena.Client.dll", Path.GetFileName(project.Game));
        Assert.DoesNotContain("{", project.Game);
    }

    [Fact]
    public void Without_a_game_the_engines_own_project_is_open()
    {
        Assert.Equal("mmo", EditorPaths.ProjectName());
        Assert.Equal("resources", Path.GetFileName(EditorPaths.FindResourcesRoot()));
    }
}
