using System.Globalization;
using Engine.Common.Core.Assets;
using Serilog;
using Serilog.Extensions.Logging;
using Engine.Server.Core.Assets;

namespace Engine.Editor.Assets;

/// <summary>
/// <c>Engine.Editor cleanup --store &lt;folder&gt; [--keep &lt;n&gt;] [--delete]</c>: says what a store holds that its newest
/// revisions don't use, and with <c>--delete</c> removes it, see <see cref="StoreCleanup"/>.
/// </summary>
internal static class CleanupCommand
{
    private const u32 DefaultKeep = 3;

    private const string Usage =
        "usage: cleanup --store <folder> [--keep <n>] [--delete]\n" +
        "        --keep     how many of the newest revisions stay (default 3)\n" +
        "        --delete   delete the rest for good; fails while an asset server or a cook uses the store";

    public static i32 Run(string[] args)
    {
        using var serilog = new LoggerConfiguration().WriteTo.Console().CreateLogger();
        using var loggers = new SerilogLoggerFactory(serilog);
        var logger = loggers.CreateLogger("Cleanup");

        string? store = null;
        var keep = DefaultKeep;
        var delete = false;
        for (var i = 0; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--store": store = value; i++; break;
                case "--keep" when u32.TryParse(value, CultureInfo.InvariantCulture, out keep) && keep > 0: i++; break;
                case "--delete": delete = true; break;
                default:
                    logger.LogError("Can't read {Argument}.\n{Usage}", args[i], Usage);
                    return 2;
            }
        }

        if (!Directory.Exists(store))
        {
            logger.LogError("There is no store {Store}.\n{Usage}", store, Usage);
            return 2;
        }

        try
        {
            using var held = delete ? StoreLock.Acquire(store, "a cleanup") : null;
            var blobs = new DiskBlobStore(store);
            var catalogs = new CatalogStore(blobs, store);
            var cleanup = StoreCleanup.Find(blobs, catalogs, keep);
            logger.LogInformation("Revisions {First} to {Last} use {Used} blobs, {UsedMegabytes:N0} MB",
                cleanup.FirstKept, catalogs.LatestRevision, cleanup.UsedBlobs, cleanup.UsedBytes / 1e6);
            if (held is not null) cleanup.Delete(blobs, catalogs, held);
            logger.LogInformation("{Done} {Revisions} older revisions and {Unused} blobs, {UnusedMegabytes:N0} MB{Hint}",
                delete ? "Deleted" : "Not needed:", cleanup.Forgotten, cleanup.Unused.Count, cleanup.UnusedBytes / 1e6,
                delete ? "" : ". --delete removes them.");
            return 0;
        }
        catch (Exception e) when (e is StoreLockedException or InvalidDataException)
        {
            logger.LogError("{Error} Nothing was deleted.", e.Message);
            return 1;
        }
    }
}
