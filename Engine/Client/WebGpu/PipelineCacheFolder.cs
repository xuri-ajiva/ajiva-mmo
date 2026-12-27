using System.Security.Cryptography;
using WebGpuSharp;

namespace Engine.Client.WebGpu;

/// <summary>
/// Keeps Dawn's compiled shaders and pipelines as files, one per entry, so only what changed is compiled at the next
/// start. Several processes may share a folder.
/// </summary>
public sealed class PipelineCacheFolder : DawnBlobCache
{
    private const string Extension = ".blob";

    private readonly string _folder;
    private readonly ILogger _logger;

    /// <param name="folder">Created when it does not exist.</param>
    public PipelineCacheFolder(string folder, ILogger logger)
    {
        _folder = Path.GetFullPath(folder);
        _logger = logger;
        Directory.CreateDirectory(_folder);
    }

    public override i32 Load(ReadOnlySpan<byte> key, Span<byte> value)
    {
        var path = PathOf(key);
        try
        {
            if (value.IsEmpty)
            {
                var file = new FileInfo(path);
                return file.Exists ? checked((i32)file.Length) : 0;
            }

            using var handle = File.OpenHandle(path);
            var read = RandomAccess.Read(handle, value, 0);
            // Trim removes the entries that were not used for the longest time.
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            return read;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(e, "Pipeline cache entry {Path} can't be read", path);
            return 0;
        }
    }

    public override void Store(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        var path = PathOf(key);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporary, value);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Pipelines compile side by side, and two that share a shader store the same entry at the same time.
            if (!File.Exists(path)) _logger.LogWarning(e, "Pipeline cache entry {Path} can't be written", path);
            TryDelete(temporary);
        }
    }

    /// <summary>Deletes the entries that were not used for the longest time until at most <paramref name="maxBytes"/> are left.</summary>
    public void Trim(i64 maxBytes)
    {
        var kept = 0L;
        foreach (var file in new DirectoryInfo(_folder).EnumerateFiles($"*{Extension}").OrderByDescending(f => f.LastWriteTimeUtc))
        {
            kept += file.Length;
            if (kept > maxBytes) TryDelete(file.FullName);
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(e, "Pipeline cache file {Path} can't be deleted", path);
        }
    }

    private string PathOf(ReadOnlySpan<byte> key)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(key, hash);
        return Path.Combine(_folder, Convert.ToHexStringLower(hash) + Extension);
    }
}
