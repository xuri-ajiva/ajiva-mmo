namespace Common.Assets;

/// <summary>
/// A blob store in a folder: one file per blob at <c>ab/abcd...</c> (the first two hex digits as a subfolder).
/// Writes go to <c>tmp/</c> and are renamed into place on commit, so a blob is never visible half written.
/// Files are opened with <see cref="FileShare.Delete"/>, so deleting a blob never breaks a reader.
/// </summary>
public sealed class DiskBlobStore : IBlobStore
{
    private const string TempFolder = "tmp";

    private readonly string _root;
    private readonly string _temp;

    public DiskBlobStore(string root)
    {
        _root = Path.GetFullPath(root);
        _temp = Path.Combine(_root, TempFolder);
        Directory.CreateDirectory(_temp);
    }

    public string Root => _root;

    public bool Contains(BlobHash hash) => File.Exists(PathOf(hash));

    public Stream? OpenRead(BlobHash hash)
    {
        try
        {
            return new FileStream(PathOf(hash), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                bufferSize: 0, FileOptions.SequentialScan);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public BlobWriter OpenWrite(BlobHash? expected = null) =>
        expected is { } hash && Contains(hash) ? new DiscardingWriter(hash) : new FileWriter(this, expected);

    public bool Delete(BlobHash hash)
    {
        var path = PathOf(hash);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    public IEnumerable<BlobHash> Enumerate()
    {
        foreach (var folder in Directory.EnumerateDirectories(_root))
        {
            if (Path.GetFileName(folder) is not { Length: 2 }) continue;
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                if (BlobHash.TryParse(Path.GetFileName(file), out var hash))
                    yield return hash;
            }
        }
    }

    private string PathOf(BlobHash hash)
    {
        var name = hash.ToString();
        return Path.Combine(_root, name[..2], name);
    }

    private sealed class FileWriter : BlobWriter
    {
        private readonly DiskBlobStore _store;
        private readonly string _tempPath;
        private readonly FileStream _file;

        public FileWriter(DiskBlobStore store, BlobHash? expected) : base(expected)
        {
            _store = store;
            _tempPath = Path.Combine(store._temp, $"{Guid.NewGuid():N}.part");
            _file = new FileStream(_tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 64 * 1024,
                FileOptions.SequentialScan);
        }

        protected override void WriteCore(ReadOnlySpan<u8> data) => _file.Write(data);

        protected override void CommitCore(BlobHash hash)
        {
            // Durable before it becomes visible: a renamed file must never hold less than its name promises.
            _file.Flush(flushToDisk: true);
            _file.Dispose();

            var target = _store.PathOf(hash);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(_tempPath, target);
            }
            catch (IOException) when (File.Exists(target))
            {
                // Another writer committed the same blob first; its bytes are identical.
                File.Delete(_tempPath);
            }
            catch
            {
                File.Delete(_tempPath);
                throw;
            }
        }

        protected override void AbortCore()
        {
            _file.Dispose();
            File.Delete(_tempPath);
        }
    }

    /// <summary>For a blob the store already has: checks the bytes against the hash but writes nothing.</summary>
    private sealed class DiscardingWriter(BlobHash expected) : BlobWriter(expected)
    {
        protected override void WriteCore(ReadOnlySpan<u8> data) { }
        protected override void CommitCore(BlobHash hash) { }
        protected override void AbortCore() { }
    }
}
