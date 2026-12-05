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
/// or <c>Client.Editor cook &lt;name&gt;.prefab.json --store &lt;folder&gt; [--key &lt;key&gt;]</c>:
/// cooks a model or a prefab (<see cref="PrefabCooker"/>) into the blob store and publishes the result as the store's
/// next catalog revision, without opening a window. It runs in the editor because the editor knows the shaders' vertex layouts. Don't run it against a
/// store an asset server is serving: the server would not see the new revision.
/// </summary>
internal static class CookCommand
{
    private const string Usage =
        "usage: cook <model> --source <folder> --store <folder> [--key <prefix>] [--scale <factor>] [--bc7 <0-4>]\n" +
        "       cook <name>.prefab.json --store <folder> [--key <key>]";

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
        AssetId root;
        if (options.Source is null)
        {
            try
            {
                root = new PrefabCooker(session, previous).Cook(options.Input, options.Key);
            }
            catch (InvalidDataException e)
            {
                logger.LogError("{Error}", e.Message);
                return 1;
            }
        }
        else
        {
            var files = new SourceFiles(options.Source);
            var unity = new UnityMaterialLibrary(options.Source);
            logger.LogInformation("Source {Source}: {Materials} Unity materials; store {Store} at revision {Revision}",
                files.Root, unity.Count, store.Root, previous?.Revision ?? 0);
            root = new ModelCooker(session, files, unity.Count > 0 ? unity : null, logger).Cook(options.Input,
                new ModelCookOptions(options.Key, PbrGBufferShader.AttributesLayout, options.Scale,
                    new TextureCookOptions(options.Bc7UberLevel)));
        }

        var catalog = session.BuildCatalog(previous);
        var catalogHash = catalogs.Publish(catalog);
        logger.LogInformation(
            "Revision {Revision} ({Catalog}): {Root} ({Key}) with {Assets} assets, {Written} bytes written, {Seconds:F1} s",
            catalog.Revision, catalogHash, root, options.Key, session.Entries.Count, session.BytesWritten,
            stopwatch.Elapsed.TotalSeconds);
        return 0;
    }

    /// <param name="Source">Null for a prefab, which refers to cooked assets instead of source files.</param>
    private sealed record Options(string Input, string? Source, string Store, string Key, f32 Scale, i32 Bc7UberLevel);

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

        var prefab = model?.EndsWith(PrefabSuffix, StringComparison.OrdinalIgnoreCase) == true;
        if (model is null || store is null || (source is null) != prefab)
        {
            error = prefab
                ? "A prefab takes --store and no --source."
                : "A model, --source and --store are required.";
            return false;
        }

        var name = prefab ? Path.GetFileName(model)[..^PrefabSuffix.Length] : Path.GetFileNameWithoutExtension(model);
        options = new Options(model, source, store, key ?? name.ToLowerInvariant(), scale, bc7);
        error = "";
        return true;
    }
}
