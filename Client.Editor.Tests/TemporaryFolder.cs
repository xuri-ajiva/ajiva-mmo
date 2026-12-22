namespace Client.Editor.Tests;

/// <summary>A folder that is deleted with everything in it when the test ends.</summary>
internal sealed class TemporaryFolder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("ajiva-level-").FullName;

    /// <summary>Copies files to the same places under this folder, and returns it.</summary>
    public string Copy(string root, params string[] files)
    {
        foreach (var file in files)
        {
            var target = System.IO.Path.Combine(Path, file);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
            File.Copy(System.IO.Path.Combine(root, file), target);
        }

        return Path;
    }

    public void Dispose() => Directory.Delete(Path, recursive: true);
}
