using Server.Common.Assets.Cooking;

namespace Client.Editor.Workspace;

/// <summary>The folder of the project the editor works on: a game's, or the engine's own <c>Client/resources</c>.</summary>
public static class EditorPaths
{
    /// <summary>Names the project's folder in the configuration. Without it the editor opens the engine's own.</summary>
    public const string ConfigurationKey = "Editor:Project";

    private static string? _cachedResourcesRoot;

    /// <summary>
    /// Opens the project in <paramref name="folder"/>. Call it before anything asks for <see cref="FindResourcesRoot"/>:
    /// what the editor shows doesn't follow a later change.
    /// </summary>
    /// <exception cref="InvalidOperationException">There is no project in the folder.</exception>
    public static void Open(string folder) => _cachedResourcesRoot = ProjectIn(folder).RootDirectory;

    /// <summary>What the opened project is called.</summary>
    public static string ProjectName()
    {
        var root = FindResourcesRoot();
        return File.Exists(Path.Combine(root, AssetProject.FileName)) ? ProjectIn(root).Name : Path.GetFileName(root);
    }

    internal static AssetProject ProjectIn(string folder)
    {
        var file = Path.GetFullPath(Path.Combine(folder, AssetProject.FileName));
        return File.Exists(file) ? AssetProject.Load(file) : throw new InvalidOperationException($"There is no project: {file} does not exist.");
    }

    /// <summary>The opened project's folder, or else the engine's, wherever the process was started.</summary>
    public static string FindResourcesRoot()
    {
        if (_cachedResourcesRoot is not null && Directory.Exists(_cachedResourcesRoot))
            return _cachedResourcesRoot;

        // Prefer the source tree's Client/resources over a bin/.../resources build-output copy.
        foreach (var start in (string[])[Directory.GetCurrentDirectory(), AppContext.BaseDirectory])
        {
            var current = Path.GetFullPath(start);
            for (var depth = 0; depth < 8 && current is not null; depth++)
            {
                var clientResources = Path.Combine(current, "Client", "resources");
                if (File.Exists(Path.Combine(clientResources, AssetProject.FileName)) || Directory.Exists(clientResources))
                    return _cachedResourcesRoot = clientResources;

                current = Path.GetDirectoryName(current);
            }
        }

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
}
