using System.Diagnostics;
using System.Globalization;
using Client.Wgsl;
using Common.Assets;
using Serilog;
using Serilog.Extensions.Logging;
using Server.Common.Assets;
using Server.Common.Assets.Cooking;

namespace Client.Editor.Assets;

/// <summary>
/// <c>Client.Editor cook &lt;model&gt; --source &lt;folder&gt; --store &lt;folder&gt; [--key &lt;prefix&gt;] [--scale &lt;f&gt;] [--bc7 &lt;0-4&gt;]</c>
/// or <c>Client.Editor cook &lt;name&gt;.prefab.json --store &lt;folder&gt; [--key &lt;key&gt;] [--source &lt;folder&gt;]</c>
/// or <c>Client.Editor cook &lt;folder&gt; --store &lt;folder&gt; [--source &lt;folder&gt;]</c>:
/// cooks a model, a prefab (<see cref="PrefabCooker"/>) or every prefab under a folder into the blob store and
/// publishes the result as the store's next catalog revision, without opening a window. Prefabs bring the model files
/// they name into the same revision (<see cref="ModelSources"/>, keyed below the source folder, which defaults to the
/// prefab's folder or the given folder). A folder's prefabs are keyed by file name; if anything fails, nothing is
/// published. It runs in the editor because the editor knows the shaders' vertex layouts. Don't run it against a
/// store an asset server is serving: the server would not see the new revision.
/// </summary>
internal static class CookCommand
{
    private const string Usage =
        "usage: cook <model> --source <folder> --store <folder> [--key <prefix>] [--scale <factor>] [--bc7 <0-4>]\n" +
        "       cook <name>.prefab.json --store <folder> [--key <key>] [--source <folder>] [--scale <factor>] [--bc7 <0-4>]\n" +
        "       cook <folder> --store <folder> [--source <folder>] [--scale <factor>] [--bc7 <0-4>]   (every *.prefab.json under it)";

    private const string PrefabSuffix = ".prefab.json";

    public static i32 Run(string[] args)
    {
        using var serilog = new LoggerConfiguration().WriteTo.Console().CreateLogger();
        using var loggers = new SerilogLoggerFactory(serilog);
        var logger = loggers.CreateLogger("Cook");

        if (!TryParse(args, out var options, out var error))
        {
            logger.LogError("{Error}\n{Usage}", error, Usage);
            return 2;
        }

        var stopwatch = Stopwatch.StartNew();
        var store = new DiskBlobStore(options.Store);
        var catalogs = new CatalogStore(store, store.Root);
        var previous = catalogs.Latest;
        var session = new CookSession(store);
        string cooked;
        if (options.Prefabs)
        {
            var folder = Directory.Exists(options.Input);
            var root = options.Source ?? (folder ? options.Input : Path.GetDirectoryName(Path.GetFullPath(options.Input))!);
            var models = new ModelSources(session, new SourceFiles(root), Unity(root, logger),
                ModelOptions(options, ""), logger);
            var prefabs = folder
                ? Directory.EnumerateFiles(options.Input, "*" + PrefabSuffix, SearchOption.AllDirectories)
                    .Order(StringComparer.Ordinal).Select(path => (Path: path, Key: PrefabKey(path))).ToList()
                : [(options.Input, options.Key)];
            if (prefabs.Count == 0)
            {
                logger.LogError("No *{Suffix} files under {Folder}.", PrefabSuffix, options.Input);
                return 1;
            }

            if (prefabs.GroupBy(prefab => prefab.Key).FirstOrDefault(group => group.Count() > 1) is { } duplicate)
            {
                logger.LogError("Several prefabs would get the key {Key}: {Files}", duplicate.Key,
                    string.Join(", ", duplicate.Select(prefab => prefab.Path)));
                return 1;
            }

            var cooker = new PrefabCooker(session, previous, models);
            foreach (var (path, key) in prefabs)
            {
                try
                {
                    logger.LogInformation("Prefab {Key}: {Id}", key, cooker.Cook(path, key));
                }
                catch (InvalidDataException e)
                {
                    logger.LogError("{File}: {Error}; nothing published", path, e.Message);
                    return 1;
                }
            }

            cooked = prefabs.Count == 1 ? prefabs[0].Key : $"{prefabs.Count} prefabs";
        }
        else
        {
            var source = options.Source!;
            var root = new ModelCooker(session, new SourceFiles(source), Unity(source, logger), logger)
                .Cook(options.Input, ModelOptions(options, options.Key)).Level;
            cooked = $"{root} ({options.Key})";
        }

        var catalog = session.BuildCatalog(previous);
        var catalogHash = catalogs.Publish(catalog);
        logger.LogInformation(
            "Revision {Revision} ({Catalog}): {Cooked} with {Assets} assets, {Written} bytes written, {Seconds:F1} s",
            catalog.Revision, catalogHash, cooked, session.Entries.Count, session.BytesWritten,
            stopwatch.Elapsed.TotalSeconds);
        return 0;
    }

    private static UnityMaterialLibrary? Unity(string source, Microsoft.Extensions.Logging.ILogger logger)
    {
        var unity = new UnityMaterialLibrary(source);
        logger.LogInformation("Source {Source}: {Materials} Unity materials", Path.GetFullPath(source), unity.Count);
        return unity.Count > 0 ? unity : null;
    }

    private static ModelCookOptions ModelOptions(Options options, string key) => new(key,
        PbrGBufferShader.AttributesLayout, options.Scale, new TextureCookOptions(options.Bc7UberLevel));

    /// <param name="Input">A model, a prefab, or a folder of prefabs.</param>
    /// <param name="Prefabs">The input is a prefab or a folder of them.</param>
    /// <param name="Source">For prefabs, where the model files they name are keyed from; null for the default.</param>
    private sealed record Options(
        string Input, bool Prefabs, string? Source, string Store, string Key, f32 Scale, i32 Bc7UberLevel);

    private static bool TryParse(string[] args, out Options options, out string error)
    {
        options = null!;
        string? model = null, source = null, store = null, key = null;
        f32 scale = 1;
        var bc7 = 1;
        for (var i = 0; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--source": source = value; i++; break;
                case "--store": store = value; i++; break;
                case "--key": key = value; i++; break;
                case "--scale" when f32.TryParse(value, CultureInfo.InvariantCulture, out scale): i++; break;
                case "--bc7" when i32.TryParse(value, CultureInfo.InvariantCulture, out bc7) && bc7 is >= 0 and <= 4: i++; break;
                case var flag when flag.StartsWith("--", StringComparison.Ordinal):
                    error = $"Unknown or invalid option {flag}.";
                    return false;
                default:
                    if (model is not null)
                    {
                        error = $"Unexpected argument {args[i]}.";
                        return false;
                    }

                    model = args[i];
                    break;
            }
        }

        var folder = model is not null && Directory.Exists(model);
        var prefab = folder || model?.EndsWith(PrefabSuffix, StringComparison.OrdinalIgnoreCase) == true;
        if (model is null || store is null || (!prefab && source is null) || (folder && key is not null))
        {
            error = folder ? "A folder of prefabs takes no --key; keys come from the file names."
                : prefab ? "A prefab needs --store."
                : "A model, --source and --store are required.";
            return false;
        }

        options = new Options(model, prefab, source, store,
            key ?? (prefab ? folder ? "" : PrefabKey(model) : Path.GetFileNameWithoutExtension(model).ToLowerInvariant()),
            scale, bc7);
        error = "";
        return true;
    }

    private static string PrefabKey(string path) => Path.GetFileName(path)[..^PrefabSuffix.Length].ToLowerInvariant();
}
