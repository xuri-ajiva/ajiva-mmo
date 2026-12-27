namespace Engine.Server.Core.Assets.Cooking;

/// <summary>
/// The files of one source folder. Model files often carry texture paths from the author's machine
/// (<c>..\..\Unity\Projects\...\Arches_Diffuse.tif</c>), so a path that does not exist below the root is found by
/// its file name instead, as long as that name is unique.
/// </summary>
public sealed class SourceFiles
{
    private readonly ILookup<string, string> _byName;

    public SourceFiles(string root)
    {
        Root = Path.GetFullPath(root);
        if (!Directory.Exists(Root)) throw new DirectoryNotFoundException(Root);
        _byName = Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)
            .ToLookup(Path.GetFileName, StringComparer.OrdinalIgnoreCase)!;
    }

    public string Root { get; }

    /// <summary>The absolute path, or null if the file is missing or its name is ambiguous.</summary>
    public string? Resolve(string path, string? relativeTo = null)
    {
        var normalized = path.Replace('\\', Path.DirectorySeparatorChar);
        foreach (var candidate in new[] { Path.Combine(relativeTo ?? Root, normalized), Path.Combine(Root, normalized) })
        {
            var full = Path.GetFullPath(candidate);
            if (full.StartsWith(Root, StringComparison.OrdinalIgnoreCase) && File.Exists(full)) return full;
        }

        var matches = _byName[Path.GetFileName(normalized)].Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    /// <summary>The path below the root with forward slashes, used in asset keys.</summary>
    public string Relative(string fullPath) => Path.GetRelativePath(Root, fullPath).Replace('\\', '/');
}
