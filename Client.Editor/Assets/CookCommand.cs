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
/// <c>Client.Editor cook &lt;model&gt; --source &lt;folder&gt; (--store &lt;folder&gt; | --server &lt;address&gt;) [--key &lt;prefix&gt;] [--scale &lt;f&gt;] [--bc7 &lt;0-4&gt;]</c>
/// or <c>Client.Editor cook &lt;name&gt;.prefab.json (--store … | --server …) [--key &lt;key&gt;] [--source &lt;folder&gt;]</c>
/// or <c>Client.Editor cook &lt;folder&gt; (--store … | --server …) [--source &lt;folder&gt;]</c>:
/// cooks a model, a prefab (<see cref="PrefabCooker"/>) or every prefab under a folder and publishes the result as the
/// next catalog revision, without opening a window: into a store folder it locks (<see cref="StoreCookTarget"/>), or
/// to the asset server serving it (<see cref="ServerCookTarget"/>). Prefabs bring the model files they name into the
/// same revision (<see cref="ModelSources"/>, keyed below the source folder, which defaults to the prefab's folder or
/// the given folder). A folder's prefabs are keyed by file name; if anything fails, nothing is published. It runs in
/// the editor because the editor knows the shaders' vertex layouts.
/// </summary>
internal static class CookCommand
{
    private const string Usage =
        "usage: cook <model> --source <folder> <target> [--key <prefix>] [--scale <factor>] [--bc7 <0-4>]\n" +
        "       cook <name>.prefab.json <target> [--key <key>] [--source <folder>] [--scale <factor>] [--bc7 <0-4>]\n" +
        "       cook <folder> <target> [--source <folder>] [--scale <factor>] [--bc7 <0-4>]   (every *.prefab.json under it)\n" +
        "       cook --shaders <target>   (the shaders this editor was built with)\n" +
        "target: --store <folder>     write the store folder directly (fails while an asset server serves it)\n" +
        "        --server <address>   publish to an asset server, e.g. quic://localhost:7779 (needs Link__TokenKey)";

    private const string PrefabSuffix = ".prefab.json";

    public static async Task<i32> RunAsync(string[] args)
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
        CookTarget target;
        try
        {
            target = options.Server is { } server
                ? await ServerCookTarget.ConnectAsync(server, loggers, CancellationToken.None)
                : new StoreCookTarget(options.Store!);
        }
        catch (CookTargetException e)
        {
            logger.LogError("{Error}", e.Message);
            return 1;
        }

        await using var _ = target;
        var session = new CookSession(target.Blobs);
        string cooked;
        if (options.Shaders)
        {
            var shaders = new CompiledShaderManager().Shaders;
            ShaderCooker.Cook(session,
                shaders.Select(shader => new ShaderData(shader.GetType().Name, shader.InterfaceHash, shader.ShaderSource)));
            cooked = $"{shaders.Count} shaders";
        }
        else if (options.Prefabs)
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

            var cooker = new PrefabCooker(session, target.Known, models);
            foreach (var (path, key) in prefabs)
            {
                try
                {
                    logger.LogInformation("Prefab {Key}: {Id}", key, cooker.Cook(path, key));
                }
                catch (InvalidDataException e)
                {
                    logger.LogError("{File}: {Error} Nothing was published.", path, e.Message);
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

        try
        {
            var (revision, where) = await target.PublishAsync(session, CancellationToken.None);
            logger.LogInformation(
                "Revision {Revision} ({Where}): {Cooked} with {Assets} assets, {Written} bytes cooked, {Seconds:F1} s",
                revision, where, cooked, session.Entries.Count, session.BytesWritten, stopwatch.Elapsed.TotalSeconds);
            return 0;
        }
        catch (CookTargetException e)
        {
            logger.LogError("{Error} Nothing was published.", e.Message);
            return 1;
        }
    }

    private static UnityMaterialLibrary? Unity(string source, Microsoft.Extensions.Logging.ILogger logger)
    {
        var unity = new UnityMaterialLibrary(source);
        logger.LogInformation("Source {Source}: {Materials} Unity materials", Path.GetFullPath(source), unity.Count);
        return unity.Count > 0 ? unity : null;
    }

    private static ModelCookOptions ModelOptions(Options options, string key) => new(key,
        PbrGBufferShader.AttributesLayout, options.Scale, new TextureCookOptions(options.Bc7UberLevel));

    /// <param name="Input">A model, a prefab, or a folder of prefabs; empty for <paramref name="Shaders"/>.</param>
    /// <param name="Prefabs">The input is a prefab or a folder of them.</param>
    /// <param name="Shaders">Cook the compiled shaders instead of an input.</param>
    /// <param name="Source">For prefabs, where the model files they name are keyed from; null for the default.</param>
    /// <param name="Store">The store folder to write, or null to publish to <paramref name="Server"/>.</param>
    private sealed record Options(string Input, bool Prefabs, bool Shaders, string? Source, string? Store,
        string? Server, string Key, f32 Scale, i32 Bc7UberLevel);

    private static bool TryParse(string[] args, out Options options, out string error)
    {
        options = null!;
        string? model = null, source = null, store = null, server = null, key = null;
        f32 scale = 1;
        var bc7 = 1;
        var shaders = false;
        for (var i = 0; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--source": source = value; i++; break;
                case "--store": store = value; i++; break;
                case "--server": server = value; i++; break;
                case "--key": key = value; i++; break;
                case "--shaders": shaders = true; break;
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
        if ((store is null) == (server is null))
        {
            error = "Give either --store or --server.";
            return false;
        }

        if (shaders)
        {
            error = model is not null || key is not null || source is not null
                ? "--shaders takes no input, --key or --source."
                : "";
            options = new Options("", false, true, null, store, server, "", scale, bc7);
            return error.Length == 0;
        }

        error = model is null ? "Name a model, a prefab or a folder of prefabs."
            : folder && key is not null ? "A folder of prefabs takes no --key; keys come from the file names."
            : !prefab && source is null ? "A model needs --source."
            : "";
        if (model is null || error.Length > 0) return false;

        options = new Options(model, prefab, false, source, store, server,
            key ?? (prefab ? folder ? "" : PrefabKey(model) : Path.GetFileNameWithoutExtension(model).ToLowerInvariant()),
            scale, bc7);
        error = "";
        return true;
    }

    private static string PrefabKey(string path) => Path.GetFileName(path)[..^PrefabSuffix.Length].ToLowerInvariant();
}
