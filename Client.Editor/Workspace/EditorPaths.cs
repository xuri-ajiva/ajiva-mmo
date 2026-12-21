using Server.Common.Assets.Cooking;

namespace Client.Editor.Workspace;

/// <summary>Locates the project's <c>Client/resources</c> root regardless of the process working directory.</summary>
public static class EditorPaths
{
    private static string? _cachedResourcesRoot;

    public static string FindResourcesRoot()
    {
        if (_cachedResourcesRoot is not null && Directory.Exists(_cachedResourcesRoot))
            return _cachedResourcesRoot;

        foreach (var start in (string[])[Directory.GetCurrentDirectory(), AppContext.BaseDirectory])
        {
            var current = Path.GetFullPath(start);
            for (var depth = 0; depth < 8 && current is not null; depth++)
            {
                if (File.Exists(Path.Combine(current, AssetProject.FileName)))
                    return _cachedResourcesRoot = current;

                var clientResources = Path.Combine(current, "Client", "resources");
                if (File.Exists(Path.Combine(clientResources, AssetProject.FileName)) || Directory.Exists(clientResources))
                    return _cachedResourcesRoot = clientResources;

                var resources = Path.Combine(current, "resources");
                if (File.Exists(Path.Combine(resources, AssetProject.FileName)))
                    return _cachedResourcesRoot = resources;

                current = Path.GetDirectoryName(current);
            }
        }

        return Path.Combine(Directory.GetCurrentDirectory(), "Client", "resources");
    }
}
