using System.Diagnostics;
using System.Globalization;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Games;
using Serilog;
using Serilog.Extensions.Logging;
using Engine.Server.Core.Assets;
using Engine.Server.Core.Assets.Cooking;

namespace Engine.Editor.Assets;

/// <summary>
/// <c>Engine.Editor cook &lt;model&gt; --source &lt;folder&gt; (--store &lt;folder&gt; | --server &lt;address&gt;) [--key &lt;prefix&gt;] [--scale &lt;f&gt;] [--bc7 &lt;0-4&gt;]</c>
/// or <c>Engine.Editor cook &lt;name&gt;.prefab.json (--store … | --server …) [--key &lt;key&gt;] [--source &lt;folder&gt;]</c>
/// or <c>Engine.Editor cook &lt;folder&gt; (--store … | --server …) [--source &lt;folder&gt;]</c>:
/// cooks a model, a prefab (<see cref="PrefabCooker"/>), a sound (<see cref="SoundCooker"/>) or every prefab, level and
/// sound under a folder and publishes the result as the
/// next catalog revision, without opening a window: into a store folder it locks (<see cref="StoreCookTarget"/>), or
/// to the asset server serving it (<see cref="ServerCookTarget"/>). Prefabs bring the model files they name into the
/// same revision (<see cref="ModelSources"/>, keyed below the source folder, which defaults to the prefab's folder or
/// the given folder). A folder's prefabs are keyed by file name; if anything fails, nothing is published. It runs in
/// the editor because the editor knows the shaders' vertex layouts.
/// </summary>
internal static class CookCommand
{
    private const string Usage =
        "usage: cook <model> --source <folder> <target> [--key <prefix>] [--scale <factor>] [--bc7 <0-4>] [--max-resolution <px>] [--strict]\n" +
        "       cook <name>.prefab.json <target> [--key <key>] [--source <folder>] [--scale <factor>] [--bc7 <0-4>] [--max-resolution <px>] [--strict]\n" +
        "       cook <name>.level.json <target> [--key <key>] [--source <folder>] [--scale <factor>] [--bc7 <0-4>] [--max-resolution <px>] [--strict] [--allow-new-tags]\n" +
        "       cook <name>.wav <target> [--source <folder>]   (with the settings in <name>.sound.json, if there are any)\n" +
        "       cook <folder> <target> [--source <folder>] [--scale <factor>] [--bc7 <0-4>] [--max-resolution <px>] [--strict] [--allow-new-tags]\n" +
        "       cook --shaders <target>   (the shaders this editor was built with)\n" +
        "target: --store <folder>     write the store folder directly (fails while an asset server serves it)\n" +
        "        --server <address>   publish to an asset server, e.g. quic://localhost:7779 (on another computer: needs Link__TokenKey)\n" +
        "        --max-resolution     cap texture longer edge in pixels (default 4096, 0 for uncapped)\n" +
        "        --strict             treat cook warnings (missing .mtl or textures) as errors\n" +
        "        --allow-new-tags     accept level tags not listed in ajiva.project.json\n" +
        "        --game <assembly>    the game whose components the prefabs and levels use";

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
            if (options.Game is { } game) GameModules.LoadAssembly(game);
        }
        catch (InvalidOperationException e)
        {
            logger.LogError("{Error}", e.Message);
            return 1;
        }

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
        if (options.Input is null)
        {
            var shaders = new CompiledShaderManager().Shaders;
            ShaderCooker.Cook(session, shaders.Select(shader => shader.ToData()));
            cooked = $"{shaders.Count} shaders";
        }
        else
        {
            try
            {
                cooked = SourceCook.Cook(session, options.Input, target.Known,
                    SourceCook.PublishedFrom(target.Assets, CancellationToken.None), logger);
            }
            catch (InvalidDataException e)
            {
                logger.LogError("{Error} Nothing was published.", e.Message);
                return 1;
            }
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

    /// <param name="Input">What to cook; null for the compiled shaders.</param>
    /// <param name="Store">The store folder to write, or null to publish to <paramref name="Server"/>.</param>
    /// <param name="Game">An assembly to load first, for its components.</param>
    private sealed record Options(SourceCookInput? Input, string? Store, string? Server, string? Game = null);

    private static bool TryParse(string[] args, out Options options, out string error)
    {
        options = null!;
        string? model = null, source = null, store = null, server = null, key = null, game = null;
        f32 scale = 1;
        var bc7 = 1;
        var maxResolution = 4096;
        var shaders = false;
        var strict = false;
        var allowNewTags = false;
        for (var i = 0; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--source": source = value; i++; break;
                case "--store": store = value; i++; break;
                case "--server": server = value; i++; break;
                case "--key": key = value; i++; break;
                case "--game": game = value; i++; break;
                case "--shaders": shaders = true; break;
                case "--strict": strict = true; break;
                case "--allow-new-tags": allowNewTags = true; break;
                case "--scale" when f32.TryParse(value, CultureInfo.InvariantCulture, out scale): i++; break;
                case "--bc7" when i32.TryParse(value, CultureInfo.InvariantCulture, out bc7) && bc7 is >= 0 and <= 4: i++; break;
                case "--max-resolution" when i32.TryParse(value, CultureInfo.InvariantCulture, out maxResolution) && maxResolution >= 0: i++; break;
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
        var authored = folder || model is not null && (SourceCook.IsPrefabFile(model) ||
            SourceCook.IsLevelFile(model) || SourceCook.IsSoundFile(model));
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
            options = new Options(null, store, server);
            return error.Length == 0;
        }

        error = model is null ? "Name a model, a prefab, a level, a sound, or a folder."
            : folder && key is not null ? "A folder takes no --key; keys come from the file names."
            : !authored && source is null ? "A model needs --source."
            : "";
        if (model is null || error.Length > 0) return false;

        options = new Options(new SourceCookInput(model, source, key, scale, bc7, strict, maxResolution, allowNewTags), store, server, game);
        error = "";
        return true;
    }
}
