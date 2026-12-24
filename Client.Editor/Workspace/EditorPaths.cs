using Common.Games;
using Server.Common.Assets.Cooking;

namespace Client.Editor.Workspace;

/// <summary>The folder of the project the editor works on: a game's, or the engine's own <c>Client/resources</c>.</summary>
public static class EditorPaths
{
    /// <summary>Names the project's folder in the configuration. Without it the editor opens the engine's own.</summary>
    public const string ConfigurationKey = "Editor:Project";

    /// <summary>The same as an argument: <c>--project Games/AimArena/Content</c>.</summary>
    public const string Argument = "--project";

    /// <summary>How deep under the repository projects are looked for, such as <c>Games/AimArena/Content</c>.</summary>
    private const i32 ProjectDepth = 3;

    private static string? _cachedResourcesRoot;

    /// <summary>
    /// Makes a project the one the editor works on, and its game's components known. Documents of the project before must
    /// be closed: what they refer to is looked for in the new one.
    /// </summary>
    public static void Open(AssetProject project, ILogger logger)
    {
        _cachedResourcesRoot = project.RootDirectory;
        logger.LogInformation("Project {Project} ({Root})", project.Name, project.RootDirectory);
        if (project.Game is not { } game) return;
        try
        {
            GameModules.LoadAssembly(game);
        }
        catch (Exception e) when (e is InvalidOperationException or FileLoadException or BadImageFormatException)
        {
            logger.LogWarning("The components of {Project} are unknown until its game is built: {Reason}", project.Name, e.Message);
        }
    }

    /// <summary>The folders under the repository with a project, the engine's own first.</summary>
    public static IReadOnlyList<string> FindProjects()
    {
        if (EngineRoot() is not { } engine) return [];
        var repository = Path.GetFullPath(Path.Combine(engine, "..", ".."));
        return [engine, .. ProjectsUnder(repository).Where(folder => !folder.Equals(engine, StringComparison.OrdinalIgnoreCase))];
    }

    internal static IEnumerable<string> ProjectsUnder(string folder, i32 depth = ProjectDepth)
    {
        if (File.Exists(Path.Combine(folder, AssetProject.FileName))) return [folder];
        if (depth == 0) return [];
        return Directory.EnumerateDirectories(folder)
            .Where(child => Path.GetFileName(child) is not ("bin" or "obj" or ['.', ..]))
            .Order(StringComparer.OrdinalIgnoreCase)
            .SelectMany(child => ProjectsUnder(child, depth - 1));
    }

    /// <summary>What the opened project is called.</summary>
    public static string ProjectName()
    {
        var root = FindResourcesRoot();
        return File.Exists(Path.Combine(root, AssetProject.FileName)) ? ProjectIn(root).Name : Path.GetFileName(root);
    }

    public static string WindowTitle() => $"{ProjectName()} - Ajiva Editor";

    /// <param name="folder">Relative to the working directory, or else to the repository.</param>
    /// <exception cref="InvalidDataException">There is no project in the folder, or it can't be read.</exception>
    public static AssetProject ProjectIn(string folder)
    {
        var file = Path.GetFullPath(Path.Combine(folder, AssetProject.FileName));
        if (!File.Exists(file) && EngineRoot() is { } engine)
        {
            var inRepository = Path.GetFullPath(Path.Combine(engine, "..", "..", folder, AssetProject.FileName));
            if (File.Exists(inRepository)) file = inRepository;
        }

        return File.Exists(file) ? AssetProject.Load(file) : throw new InvalidDataException($"There is no project: {file} does not exist.");
    }

    /// <summary>The opened project's folder, or else the engine's, wherever the process was started.</summary>
    public static string FindResourcesRoot()
    {
        if (_cachedResourcesRoot is not null && Directory.Exists(_cachedResourcesRoot))
            return _cachedResourcesRoot;

        // Prefer the source tree's Client/resources over a bin/.../resources build-output copy.
        if (EngineRoot() is { } engine) return _cachedResourcesRoot = engine;

        foreach (var start in (string[])[Directory.GetCurrentDirectory(), AppContext.BaseDirectory])
        {
            var current = Path.GetFullPath(start);
            for (var depth = 0; depth < 8 && current is not null; depth++)
            {
                if (File.Exists(Path.Combine(current, AssetProject.FileName)))
                    return _cachedResourcesRoot = current;

                var resources = Path.Combine(current, "resources");
                if (File.Exists(Path.Combine(resources, AssetProject.FileName)))
                    return _cachedResourcesRoot = resources;

                current = Path.GetDirectoryName(current);
            }
        }

        return Path.Combine(Directory.GetCurrentDirectory(), "Client", "resources");
    }

    /// <summary>The source tree's <c>Client/resources</c>, or null outside of one.</summary>
    private static string? EngineRoot()
    {
        foreach (var start in (string[])[Directory.GetCurrentDirectory(), AppContext.BaseDirectory])
        {
            var current = Path.GetFullPath(start);
            for (var depth = 0; depth < 8 && current is not null; depth++)
            {
                var clientResources = Path.Combine(current, "Client", "resources");
                if (Directory.Exists(clientResources)) return clientResources;
                current = Path.GetDirectoryName(current);
            }
        }

        return null;
    }
}
