using System.Globalization;

namespace Engine.Server.Core.Assets;

/// <summary>Another process writes to the store; <see cref="Exception.Message"/> says who.</summary>
public sealed class StoreLockedException(string message, Exception inner) : IOException(message, inner);

/// <summary>
/// The right to write a store folder (blobs and catalog revisions), held by the asset server while it serves and by
/// a cook while it runs, so two writers can't publish the same revision number with different content. It is an open
/// handle on <c>.lock</c> without sharing: the OS releases it when the process ends, also when it crashes. Who holds it
/// is written to <c>.lock-holder</c>, which others can still read.
/// </summary>
public sealed class StoreLock : IDisposable
{
    private const string LockFile = ".lock", HolderFile = ".lock-holder";

    private readonly FileStream _handle;

    private StoreLock(FileStream handle) => _handle = handle;

    /// <param name="holder">Names the writer in the message other writers get, for example <c>asset server</c>.</param>
    /// <exception cref="StoreLockedException">Another process holds the lock.</exception>
    public static StoreLock Acquire(string folder, string holder)
    {
        Directory.CreateDirectory(folder);
        FileStream handle;
        try
        {
            handle = new FileStream(Path.Combine(folder, LockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None);
        }
        catch (IOException e)
        {
            var holderPath = Path.Combine(folder, HolderFile);
            var current = File.Exists(holderPath) ? File.ReadAllText(holderPath).Trim() : "another process";
            throw new StoreLockedException($"The store {Path.GetFullPath(folder)} is in use by {current}.", e);
        }

        File.WriteAllText(Path.Combine(folder, HolderFile), string.Create(CultureInfo.InvariantCulture,
            $"{holder} (process {Environment.ProcessId}, since {DateTime.Now:yyyy-MM-dd HH:mm:ss})"));
        return new StoreLock(handle);
    }

    public void Dispose() => _handle.Dispose();
}
