using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Engine.Client.Renderer.ClientCommon;
using Engine.Editor.Assets;
using Engine.Editor.Documents;
using Engine.Editor.Shaders;
using Engine.Editor.Workspace;
using Engine.Client.Core.Game;
using Engine.Client.Renderer;
using Engine.Client.Renderer.Capture;
using Engine.Client.Renderer.Instancing;
using Engine.Client.Renderer.Particles;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Culling;
using Engine.Client.Renderer.Profiling;
using Engine.Client.Renderer.Renderers;
using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.VirtualFramebuffers;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Common.Core.Systems;
using MemoryPack;
using Microsoft.Extensions.Configuration;
using Serilog;
using Serilog.Extensions.Logging;
using Engine.Server.Core.Assets;
using WebGpuSharp;

namespace Engine.Editor.Shots;

/// <summary>
/// Renders views of a level without a window: loads it from a store folder, adds the shot file's entities, and writes
/// one PNG per camera. For checking rendering changes by looking at the pictures, and later for comparing them.
/// </summary>
internal static class ShotCommand
{
    private const string Usage =
        "usage: shot <file>.shot.json... --store <folder> [--out <folder>] [--time <frames>]\n" +
        "       shot --list --store <folder>   (the levels in the store and their extent in metres)\n" +
        "       shot --serve --store <folder>  (stays, and does the work of later calls without starting up again)\n" +
        "       shot --stop --store <folder>   (stops that one, for example to build)\n" +
        "file:  one or more; shaders are compiled from their sources if those changed since the build\n" +
        "out:   where the PNGs go, next to the first shot file by default\n" +
        "time:  also render each camera that many more frames and write the median GPU time of each pass to\n" +
        "       timings.md next to the PNGs";

    /// <summary>The world-space box around every mesh instance of a level, for placing cameras.</summary>
    private static (Vector3 Min, Vector3 Max) WorldBounds(IBlobStore blobs, AssetEntry level)
    {
        var blob = level.Blobs.First(AssetResources.IsRenderBlob);
        var levelData = MemoryPackSerializer.Deserialize<LevelRenderData>(BlobContent.Read(blobs, blob))
                        ?? throw new InvalidDataException($"Level {level.Name} is empty.");
        var scene = levelData.Geometry;
        var meshes = scene.Meshes.ToDictionary(m => m.Mesh);
        var (min, max) = (new Vector3(float.PositiveInfinity), new Vector3(float.NegativeInfinity));
        foreach (var instance in scene.Instances)
        {
            var bounds = meshes[instance.Mesh];
            for (var corner = 0; corner < 8; corner++)
            {
                var local = new Vector3((corner & 1) == 0 ? bounds.Min.X : bounds.Max.X,
                    (corner & 2) == 0 ? bounds.Min.Y : bounds.Max.Y, (corner & 4) == 0 ? bounds.Min.Z : bounds.Max.Z);
                var world = Vector3.Transform(local, instance.Transform);
                (min, max) = (Vector3.Min(min, world), Vector3.Max(max, world));
            }
        }

        return (min, max);
    }

    /// <summary>How long a level may take to load before the shot gives up.</summary>
    private static readonly TimeSpan LoadTimeout = TimeSpan.FromMinutes(3);

    public static async Task<i32> RunAsync(string[] args)
    {
        var relay = new ShotLog();
        using var serilog = new LoggerConfiguration().MinimumLevel.Information().WriteTo.Console().WriteTo.Sink(relay).CreateLogger();
        using var loggers = new SerilogLoggerFactory(serilog);
        var logger = loggers.CreateLogger("Shot");

        if (!TryParse(args, out var options, out var error))
        {
            logger.LogError("{Error}\n{Usage}", error, Usage);
            return 2;
        }

        if (!Directory.Exists(options.Store))
        {
            logger.LogError("No asset store at {Folder}.", options.Store);
            return 1;
        }

        switch (options.Mode)
        {
            case Mode.List:
                List(options.Store, logger);
                return 0;
            case Mode.Serve:
                return await ServeAsync(options.Store, serilog, relay, logger);
            case Mode.Stop:
                if (await ShotServer.TrySendAsync(options.Store, args) is null) logger.LogInformation("No server runs here.");
                return 0;
        }

        if (LoadShots(options, logger) is not { } shots) return 1;

        // Where moving lights end up would show in the server's next pictures.
        if (shots.All(s => s.Shot.FrameSeconds == 0) && await ShotServer.TrySendAsync(options.Store, args) is { } exitCode)
            return exitCode;

        await using var session = await Session.StartAsync(options.Store, serilog, logger);
        return session is not null && await session.ShootAsync(shots, options, logger) ? 0 : 1;
    }

    private static async Task<i32> ServeAsync(string store, Serilog.ILogger serilog, ShotLog relay,
        Microsoft.Extensions.Logging.ILogger logger)
    {
        var session = await Session.StartAsync(store, serilog, logger);
        if (session is null) return 1;
        try
        {
            logger.LogInformation("Ready for shot calls");
            await ShotServer.RunAsync(store, RunCallAsync, relay);
            return 0;
        }
        catch (Exception e) when (session is not null && e is IOException or UnauthorizedAccessException)
        {
            logger.LogError("There is a server for this store already: {Error}", e.Message);
            return 1;
        }
        finally
        {
            if (session is not null) await session.DisposeAsync();
        }

        async Task<i32?> RunCallAsync(string[] args)
        {
            if (!TryParse(args, out var options, out _) || options.Mode == Mode.Stop) return null;
            if (LoadShots(options, logger) is not { } shots) return 1;
            try
            {
                if (session is { IsUpToDate: false }) await RestartAsync();
                session ??= await Session.StartAsync(store, serilog, logger);
                return session is not null && await session.ShootAsync(shots, options, logger) ? 0 : 1;
            }
            catch (Exception e)
            {
                logger.LogError(e, "The call failed; the next one starts from scratch");
                await RestartAsync();
                return 1;
            }
        }

        async Task RestartAsync()
        {
            var last = session;
            session = null;
            if (last is not null) await last.DisposeAsync();
        }
    }

    private static void List(string folder, Microsoft.Extensions.Logging.ILogger logger)
    {
        var store = new StoreAssetSource(folder);
        foreach (var entry in store.Latest?.Entries.Where(e => e.Type == AssetType.Level) ?? [])
        {
            try
            {
                var (min, max) = WorldBounds(store.Blobs, entry);
                Console.WriteLine(FormattableString.Invariant(
                    $"{entry.Name}  x {min.X:F1}..{max.X:F1}  y {min.Y:F1}..{max.Y:F1}  z {min.Z:F1}..{max.Z:F1}"));
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentOutOfRangeException or MemoryPackSerializationException)
            {
                logger.LogWarning(e, "Level {Level} cannot be read (needs recook)", entry.Name);
                Console.WriteLine($"{entry.Name}  (unreadable / needs recook)");
            }
        }
    }

    private static List<(string Name, ShotFile Shot)>? LoadShots(Options options, Microsoft.Extensions.Logging.ILogger logger)
    {
        var shots = new List<(string Name, ShotFile Shot)>();
        foreach (var file in options.Files)
        {
            try
            {
                shots.Add((Path.GetFileName(file).Replace(".shot.json", ""), ShotFile.Load(file)));
            }
            catch (Exception e) when (e is IOException or JsonException or InvalidDataException)
            {
                logger.LogError("Can't read {File}: {Error}", file, e.Message);
                return null;
            }
        }

        if (shots.SelectMany(s => s.Shot.Cameras).GroupBy(camera => camera.Name).FirstOrDefault(g => g.Count() > 1) is { } twice)
        {
            logger.LogError("Several cameras are called {Name}; their pictures would overwrite each other.", twice.Key);
            return null;
        }

        if (shots.Count > 1 && shots.Any(s => s.Shot.FrameSeconds != 0))
        {
            logger.LogError("A file with frameSeconds needs a run of its own: where its lights end up would show in the next file.");
            return null;
        }

        return shots;
    }

    /// <summary>A GPU with everything that renders, on one revision of a store.</summary>
    private sealed class Session : IAsyncDisposable
    {
        private readonly IHost _host;
        private readonly StoreAssetSource _store;
        private readonly Shooter _shooter;
        private readonly i32 _code = HotReload.Version;

        private Session(IHost host, StoreAssetSource store)
        {
            (_host, _store) = (host, store);
            _shooter = host.Services.GetRequiredService<Shooter>();
            _shooter.Start();
        }

        public static async Task<Session?> StartAsync(string folder, Serilog.ILogger serilog, Microsoft.Extensions.Logging.ILogger logger)
        {
            var store = new StoreAssetSource(folder);
            var host = BuildHost(store, serilog);
            try
            {
                await host.StartAsync();
                return new Session(host, store);
            }
            catch (GpuUnavailableException e)
            {
                logger.LogError("No GPU to render with: {Error}", e.Message);
                host.Dispose();
                return null;
            }
        }

        /// <summary>Not after a change to the code either: what ran at the start, like the setup of a pipeline, ran in its old version.</summary>
        public bool IsUpToDate => _store.IsUpToDate && _code == HotReload.Version;

        public async Task<bool> ShootAsync(IReadOnlyList<(string Name, ShotFile Shot)> shots, Options options,
            Microsoft.Extensions.Logging.ILogger logger)
        {
            var broken = await _host.Services.GetRequiredService<ShaderReloadManager>().ReloadChangedAsync(Stopwatch.GetTimestamp());
            if (broken.Count > 0)
            {
                logger.LogError("No pictures, since these shaders don't compile:\n{Shaders:l}",
                    string.Join('\n', broken.SelectMany(shader => shader.Describe())));
                return false;
            }

            var output = options.Out ?? Path.GetDirectoryName(Path.GetFullPath(options.Files[0]))!;
            return await _shooter.RunAsync(shots, output, options.TimedFrames, logger);
        }

        public async ValueTask DisposeAsync()
        {
            _shooter.Stop();
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    private static IHost BuildHost(StoreAssetSource store, Serilog.ILogger serilog)
    {
        var data = Path.GetFullPath(Path.Combine(EditorPaths.FindContentRoot(), ".."));
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
            { DisableDefaults = true, ContentRootPath = data });
        builder.Configuration.AddInMemoryCollection([
            // The editor's: compiling every shader again takes far longer than the pictures.
            new($"{GpuOptions.SectionName}:{nameof(GpuOptions.PipelineCacheFolder)}", Path.Combine(data, "Cache", "pipelines")),
            new($"{GpuOptions.SectionName}:OptionalFeatures:0", nameof(FeatureName.TimestampQuery)),
            new($"{GpuOptions.SectionName}:DisabledToggles:0", "timestamp_quantization"),
        ]);
        builder.Logging.ClearProviders().AddProvider(new SerilogLoggerProvider(serilog))
            .AddFilter("Microsoft.Hosting", LogLevel.Warning);
        builder.Services.AddMetrics();
        builder.Services.AddSingleton(new Instrumentation("Engine.Editor.Shot", "1.0.0"));
        builder.Services.AddSingleton<IAssetSource>(store);
        builder.Services.AddSingleton(store);
        builder.Services.AddWebGpu(builder.Configuration, [.. DawnFeatures.ForMultiThreadedDevice, FeatureName.TextureCompressionBC]);
        builder.Services.AddService<ResourceManager>();
        builder.Services.AddSingleton<ShaderReloadManager>();
        builder.Services.AddSingleton<IShaderManager>(provider => provider.GetRequiredService<ShaderReloadManager>());
        builder.Services.AddSingleton<Scene>();
        builder.Services.AddSingleton<NClientEcsWorld>();
        builder.Services.AddSingleton<IRenderableInstanceCollectionBuilder, UnifiedRenderableInstanceCollectionBuilder>();
        builder.Services.AddSingleton<FreeCamera>();
        builder.Services.AddSingleton<ShotView>();
        builder.Services.AddSingleton<ICamera>(provider => provider.GetRequiredService<ShotView>());
        builder.Services.AddSingleton<ShotLines>();
        builder.Services.AddSingleton<IDebugLineSource>(provider => provider.GetRequiredService<ShotLines>());
        builder.Services.AddSingleton<Instanced3dDeferredRenderer>();
        builder.Services.AddSingleton<Shooter>();
        return builder.Build();
    }

    private enum Mode
    {
        Shoot,
        List,
        Serve,
        Stop,
    }

    private sealed record Options(IReadOnlyList<string> Files, string Store, string? Out, Mode Mode, u32 TimedFrames);

    private static bool TryParse(string[] args, out Options options, out string error)
    {
        options = null!;
        string? store = null, output = null;
        var files = new List<string>();
        var mode = Mode.Shoot;
        u32 timedFrames = 0;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--store" when i + 1 < args.Length:
                    store = Path.GetFullPath(args[++i]);
                    break;
                case "--out" when i + 1 < args.Length:
                    output = args[++i];
                    break;
                case "--list":
                    mode = Mode.List;
                    break;
                case "--serve":
                    mode = Mode.Serve;
                    break;
                case "--stop":
                    mode = Mode.Stop;
                    break;
                case "--time" when i + 1 < args.Length:
                    if (!u32.TryParse(args[++i], out timedFrames) || timedFrames == 0)
                    {
                        error = $"--time needs a frame count, not {args[i]}.";
                        return false;
                    }

                    break;
                case var arg when !arg.StartsWith("--"):
                    files.Add(arg);
                    break;
                default:
                    error = $"Unexpected argument {args[i]}.";
                    return false;
            }
        }

        if (store is null)
        {
            error = "--store is missing.";
            return false;
        }

        if (mode == Mode.Shoot && files.Count == 0)
        {
            error = "The shot file is missing.";
            return false;
        }

        options = new Options(files, store, output, mode, timedFrames);
        error = "";
        return true;
    }

    /// <summary>Drives frames the way the desktop loop does, on the calling thread.</summary>
    private sealed class Shooter(
        GpuContext gpu,
        GpuUploadQueue uploads,
        GpuRetireQueue retire,
        Scene scene,
        NClientEcsWorld world,
        FreeCamera camera,
        ShotView shotView,
        ShotLines lines,
        ResourceManager loader,
        StoreAssetSource store,
        Instanced3dDeferredRenderer renderer)
    {
        private const int SettleFrames = 32;
        private const int MovingFrames = 60; // Longer than any average over frames goes back.
        private const int MostFrames = 500; // To wait for the shadow maps of many lights.

        // What the renderer does when a shot file leaves a setting out.
        private readonly RenderPath _renderPath = renderer.RenderPath;
        private readonly Fog _fog = renderer.Fog;
        private readonly Bloom _bloom = renderer.Bloom;
        private readonly DepthOfField _depthOfField = renderer.DepthOfField;
        private readonly IndirectLighting _indirectLighting = renderer.IndirectLighting;
        private readonly Reflections _reflections = renderer.Reflections;
        private readonly Sun _sun = renderer.Sun;
        private readonly SkyLight _skyLight = renderer.SkyLight;
        private readonly SunShadows _sunShadows = renderer.SunShadows;
        private readonly MeshDetail _meshDetail = renderer.MeshDetail;
        private readonly u64 _gpuMemory = scene.Assets!.Details.Budget;

        private readonly RenderWorld _world = renderer.ActiveWorld;

        private u64 _frame;
        private LevelShadowSync? _document;

        public void Start()
        {
            world.InitGrid(new SpacialGridInfo(new ChunkCoord(32, 32, 32, 1)));
            renderer.Initiallize();
            renderer.DetailInterval = TimeSpan.Zero; // So that each frame tells whether something is missing.
        }

        public void Stop()
        {
            renderer.Teardown();
            scene.UnloadLevel();
            retire.Flush();
        }

        /// <param name="timedFrames">Frames to time per camera after its picture; 0 for none.</param>
        public async Task<bool> RunAsync(IReadOnlyList<(string Name, ShotFile Shot)> shots, string output, u32 timedFrames,
            Microsoft.Extensions.Logging.ILogger logger)
        {
            if (timedFrames > 0 && !gpu.Device.HasFeature(FeatureName.TimestampQuery))
            {
                logger.LogError("This GPU can't time passes.");
                return false;
            }

            using var timer = timedFrames > 0 ? new GpuTimer(gpu.Device) : null;
            var tables = new List<string>();
            foreach (var (name, shot) in shots)
            {
                if (await RunAsync(shot, output, timer, timedFrames, logger) is not { } timings) return false;
                if (timer is null) continue;
                var table = TimingTable(shot, timings);
                tables.Add(shots.Count > 1 ? $"## {name}{Environment.NewLine}{Environment.NewLine}{table}" : table);
            }

            if (timer is not null)
            {
                var path = Path.Combine(output, "timings.md");
                await File.WriteAllTextAsync(path, string.Join(Environment.NewLine, tables));
                logger.LogInformation("Wrote {Path}", path);
            }

            return true;
        }

        private void ResetDefaults()
        {
            renderer.ColorGrading = new ColorGrading();
            renderer.CameraLook = new CameraLook();
            renderer.AutoExposure = new AutoExposure(Enabled: false);
            renderer.RenderPath = _renderPath;
            renderer.Fog = _fog;
            renderer.Bloom = _bloom;
            renderer.DepthOfField = _depthOfField;
            renderer.IndirectLighting = _indirectLighting;
            renderer.Reflections = _reflections;
            renderer.Rain = new Rain();
            renderer.Sun = _sun;
            renderer.SkyLight = _skyLight;
            renderer.SunShadows = _sunShadows;
            renderer.MeshDetail = _meshDetail;
            renderer.SurfaceView = SurfaceView.Shaded;
            renderer.AmbientColor = Vector3.Zero;
            renderer.Particles.Clear();
            renderer.Particles.Enabled = false;
            renderer.Particles.Paused = false;
            renderer.Particles.TimeScale = 1f;
            renderer.Particles.Collision = true;
            renderer.Particles.FlashLights = true;
            renderer.Particles.Wind = new Vector3(0.8f, 0f, 0.3f);
        }

        private void ApplyOverrides(ShotFile shot, bool hasLevelEnvironment)
        {
            if (shot.Exposure is not null || shot.ToneMapper is not null)
                renderer.ColorGrading = renderer.ColorGrading with
                {
                    Exposure = shot.Exposure ?? renderer.ColorGrading.Exposure,
                    ToneMapper = shot.ToneMapper ?? renderer.ColorGrading.ToneMapper,
                };
            if (shot.AutoExposure is { } autoExposure)
                renderer.AutoExposure = autoExposure;
            else if (!hasLevelEnvironment)
                renderer.AutoExposure = new AutoExposure(Enabled: false);
            // Without time passing it would never get anywhere.
            if (shot.FrameSeconds == 0)
                renderer.AutoExposure = renderer.AutoExposure with { BrightenSeconds = 0, DarkenSeconds = 0 };
            if (shot.RenderPath is { } path) renderer.RenderPath = path;
            renderer.EdgeSampling = shot.EdgeSampling;
            if (shot.Fog is { } fog) renderer.Fog = fog with { Enabled = true };
            if (shot.Bloom is { } bloom) renderer.Bloom = bloom;
            if (shot.CameraLook is { } look) renderer.CameraLook = look;
            if (shot.DepthOfField is { } depthOfField) renderer.DepthOfField = depthOfField;
            if (shot.IndirectLighting is { } indirect) renderer.IndirectLighting = indirect;
            if (shot.Reflections is { } reflections) renderer.Reflections = reflections;
            if (shot.Sun is { } sun) renderer.Sun = sun;
            if (shot.SkyLight is { } sky) renderer.SkyLight = sky;
            if (shot.SunShadows is { } sunShadows) renderer.SunShadows = sunShadows;
            renderer.SurfaceView = shot.SurfaceView;
            if (shot.MeshDetail is { } detail) renderer.MeshDetail = detail;
            renderer.ExtraLights = shot.ExtraLights;
            renderer.OcclusionCulling = shot.OcclusionCulling;
        }

        private static LightShadows LightShadowsOf(ShotFile shot)
        {
            var shadows = shot.LightShadows ?? new LightShadows();
            // Without time passing, nothing would ever fade in, and every camera would keep the last one's shadows.
            return shot.FrameSeconds == 0 ? shadows with { FadeSeconds = 0, HoldSeconds = 0 } : shadows;
        }

        /// <returns>One entry per camera when <paramref name="timer"/> is set; null if the level didn't load.</returns>
        private async Task<List<CameraTiming>?> RunAsync(ShotFile shot, string output, GpuTimer? timer, u32 timedFrames,
            Microsoft.Extensions.Logging.ILogger logger)
        {
            ResetDefaults();
            renderer.LightShadows = LightShadowsOf(shot) with { Enabled = false }; // Until the level is there.
            _frame = 0;
            var timings = new List<CameraTiming>();
            var entities = new List<EntityId>();
            try
            {
                scene.Assets!.Details.Budget = shot.GpuMemory is { } megabytes ? (u64)megabytes << 20 : _gpuMemory;
                Look(shot.Cameras[0]); // What it needs is loaded first.
                if (shot.Level is { } level && !await LoadAsync(level, shot, logger)) return null;
                if (shot.Document is { } document && !await ShowAsync(document, logger)) return null;
                renderer.SyncLevelData();
                await lines.UseAsync(shot);
                ApplyOverrides(shot, scene.CurrentLevelData?.Environment is not null);
                foreach (var entity in shot.Entities ?? []) entities.Add(Spawn(entity));
                // Lights keep the shadow maps they got, so had they been on while loading, the pictures would depend on
                // how many frames that took.
                renderer.LightShadows = LightShadowsOf(shot);

                foreach (var view in shot.Cameras)
                {
                    Look(view);
                    renderer.CutCamera();
                    renderer.RestartMotion(); // So that a picture doesn't depend on those before it.
                    // Re-evaluate mood zones for this camera before applying any per-shot overrides.
                    renderer.ApplyLevelEnvironment = true;
                    renderer.ApplyActiveZones(view.PositionVector);
                    renderer.ApplyLevelEnvironment = false;
                    ApplyOverrides(shot, scene.CurrentLevelData?.Environment is not null);
                    // The first frame builds the draws of new entities. Indirect light reads the frame before, so it
                    // bounces once more each frame, and it averages the last frames.
                    var settle = 0;
                    var time = Stopwatch.StartNew();
                    for (var i = 1; i < MostFrames; i++)
                    {
                        Frame(shot);
                        if (scene.IsStreaming && time.Elapsed < LoadTimeout)
                        {
                            await Task.Delay(1);
                            (i, settle) = (1, 0);
                            continue;
                        }

                        var busy = renderer.LightShadowMaps.Waiting > 0 || renderer.PendingProbes > 0 ||
                                   renderer.WaitingSunShadows > 0 || renderer.PendingEntityAssets || scene.IsStreaming;
                        if (busy)
                        {
                            if (renderer.PendingEntityAssets || scene.IsStreaming) await Task.Delay(1);
                            settle = 0;
                            continue;
                        }

                        if (++settle >= SettleFrames) break;
                    }

                    var moreFrames = view.Step is null ? 0 : MovingFrames;
                    if (shot.Particles is { } shotParticles)
                    {
                        SetupParticles(shotParticles);
                        moreFrames = Math.Max(Math.Max(moreFrames, 1), (i32)MathF.Ceiling(shotParticles.WarmupSeconds * 60f));
                    }

                    for (var i = moreFrames; i > 0; i--)
                    {
                        camera.SetPosition(view.PositionVector - view.StepVector * i);
                        Frame(shot, deltaOverride: shot.Particles is not null ? 1f / 60f : null);
                    }

                    camera.SetPosition(view.PositionVector);

                    var color = Frame(shot, deltaOverride: shot.Particles is not null ? 1f / 60f : null)
                                ?? throw new InvalidOperationException("The renderer drew nothing.");
                    var image = await FrameCapture.ReadAsync(gpu, color.Tex, shot.Width, shot.Height);
                    var path = Path.Combine(output, $"{view.Name}.png");
                    image.SavePng(path);
                    logger.LogInformation("Wrote {Path}", path);
                    var broken = await FrameCapture.CountBrokenAsync(gpu, renderer.LitScene!, shot.Width, shot.Height);
                    if (broken > 0)
                        logger.LogWarning("{Camera} has {Pixels} pixels whose light is infinite or no number", view.Name, broken);
                    var details = scene.Assets!.Details.State;
                    logger.LogInformation("{Camera} settled after {Milliseconds} ms, with {Megabytes:F1} MB of meshes and textures, {Refused:F1} MB more don't fit",
                        view.Name, time.ElapsedMilliseconds, details.Bytes / 1048576.0, details.RefusedBytes / 1048576.0);
                    if (timer is not null) timings.Add(new CameraTiming(view.Name, await TimeAsync(shot, view, timer, timedFrames), renderer.CameraMeshlets ?? default));
                }

                return timings;
            }
            finally
            {
                foreach (var entity in entities) world.DeleteEntity(entity);
                _document?.Clear();
                (_document, lines.Document) = (null, null);
                var shown = renderer.ActiveWorld;
                renderer.SetWorld(_world);
                if (shown != _world) shown.Dispose();
                renderer.ApplyLevelEnvironment = true;
                scene.UnloadLevel();
                // Otherwise the next file's level seems to be the same one still, if it has the same environment.
                renderer.SyncLevelData();
            }
        }

        private void Look(ShotCamera view)
        {
            camera.SetPosition(view.PositionVector);
            camera.SetLookDirection(view.Yaw, view.Pitch);
            camera.SetFieldOfView(view.Fov ?? FreeCamera.DefaultFieldOfView);
            shotView.Observe(view.Observes);
        }

        /// <summary>Shows a level document the way the editor does, without cooking it.</summary>
        private async Task<bool> ShowAsync(string path, Microsoft.Extensions.Logging.ILogger logger)
        {
            LevelDocument document;
            try
            {
                document = LevelDocument.Load(path);
            }
            catch (Exception e) when (e is IOException or JsonException or InvalidDataException)
            {
                logger.LogError("Can't read {File}: {Error}", path, e.Message);
                return false;
            }

            var previews = new PreviewAssets(scene.Assets!, logger);
            var materials = new MaterialLibrary(previews, scene.Assets!.Previews,
                new MaterialTextures(scene.Assets.Source.Blobs, scene.Assets.Previews, logger))
            {
                CatalogContains = id => store.Latest?.TryGet(id, out _) == true,
            };
            var shadow = new RenderWorld(path, isLive: false, world, scene,
                new UnifiedRenderableInstanceCollectionBuilder(world, loader, scene, shotView), shotView, debugLineSources: [lines]);
            _document = lines.Document = new LevelShadowSync(shadow, previews, materials);
            renderer.SetWorld(shadow);
            i32 version;
            do
            {
                version = previews.Version;
                _document.Sync(document, materials.CatalogContains);
                materials.Update();
                await Task.WhenAll(previews.IdleAsync(), materials.Textures.IdleAsync());
            } while (version != previews.Version);

            foreach (var node in document.AllNodes())
                if (_document.ProblemOf(node.Id) is { } problem)
                    logger.LogWarning("{Node}: {Problem}", node.Name, problem);
            if (_document.LevelProblem is { } environment) logger.LogWarning("Environment: {Problem}", environment);
            return true;
        }

        private async Task<bool> LoadAsync(string level, ShotFile shot, Microsoft.Extensions.Logging.ILogger logger)
        {
            var previous = scene.AssetLevel; // Stays until the new load has started.
            scene.LoadLevel(level);
            var time = Stopwatch.StartNew();
            while (time.Elapsed < LoadTimeout)
            {
                Frame(shot);
                switch (ReferenceEquals(scene.AssetLevel, previous) ? null : scene.AssetLevel)
                {
                    case { Phase: LevelLoadPhase.Failed } failed:
                        logger.LogError("Level {Level} failed to load: {Error}", level, failed.Error);
                        return false;
                    case { Phase: LevelLoadPhase.Loaded }:
                        logger.LogInformation("Level {Level} loaded in {Seconds:F1} s", level,
                            time.Elapsed.TotalSeconds);
                        return true;
                }

                await Task.Delay(1);
            }

            logger.LogError("Level {Level} didn't load within {Timeout}", level, LoadTimeout);
            return false;
        }

        private EntityId Spawn(ShotEntity spawn)
        {
            var entity = world.CreateEntity();
            world.Position.Set(entity, new Position(spawn.PositionVector));
            world.Rotation.Set(entity, new Rotation(spawn.RotationQuaternion));
            world.Scale.Set(entity, new Scale { Value = spawn.ScaleVector });
            world.Renderable.Set(entity, new Renderable
            {
                Mesh = spawn.Mesh is { } mesh ? AssetId.FromKey(mesh) : default,
                Material = spawn.Material is { } material ? AssetId.FromKey(material) : default,
            });
            if (spawn.Animation is { } animation)
            {
                world.Animator.Set(entity, new Animator
                {
                    Clip = AssetId.FromKey(animation),
                    Time = spawn.AnimationTime,
                    Speed = spawn.AnimationSpeed,
                    Loop = spawn.AnimationLoop,
                    BlendFromClip = spawn.BlendFrom is { } from ? AssetId.FromKey(from) : default,
                    BlendFromTime = spawn.BlendFromTime,
                    BlendWeight = spawn.BlendWeight,
                });
            }
            return entity;
        }

        /// <summary>Renders <paramref name="frames"/> frames and returns the median of each time.</summary>
        private async Task<GpuFrameTimes> TimeAsync(ShotFile shot, ShotCamera view, GpuTimer timer, u32 frames)
        {
            (renderer.GpuTimer, renderer.CountMeshlets) = (timer, true);
            try
            {
                var samples = new List<GpuFrameTimes>();
                for (var i = 0; i < frames; i++)
                {
                    camera.SetPosition(view.PositionVector + view.StepVector * i);
                    Frame(shot);
                    samples.Add(await timer.ReadAsync(gpu.Queue) ??
                                throw new InvalidOperationException("The renderer timed no pass."));
                }

                var labels = samples.SelectMany(s => s.Passes).Select(pass => pass.Label).Distinct();
                return new GpuFrameTimes(
                    [.. labels.Select(label => (label, Median(samples.Select(s => PassTime(s, label)))))],
                    Median(samples.Select(s => s.InPasses)), Median(samples.Select(s => s.Frame)));
            }
            finally
            {
                renderer.GpuTimer = null;
            }

            static double Median(IEnumerable<double> values)
            {
                var sorted = values.Order().ToArray();
                return sorted.Length % 2 == 1
                    ? sorted[sorted.Length / 2]
                    : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
            }
        }

        /// <summary>The time of the passes called <paramref name="label"/>; zero in a frame that ran none.</summary>
        private static double PassTime(GpuFrameTimes times, string label) =>
            times.Passes.FirstOrDefault(pass => pass.Label == label).Milliseconds;

        /// <param name="Meshlets">What the camera drew.</param>
        private sealed record CameraTiming(string Camera, GpuFrameTimes Times, MeshletCounts Meshlets);

        /// <summary>A markdown table: one row per pass, one column per camera, the whole frame and what was drawn.</summary>
        private string TimingTable(ShotFile shot, List<CameraTiming> timings)
        {
            var text = new StringBuilder();
            text.AppendLine(FormattableString.Invariant(
                $"GPU time in ms, median per frame, {shot.Width}x{shot.Height}, {gpu.AdapterInfo.Device}"));
            text.AppendLine();
            text.AppendLine($"| Pass | {string.Join(" | ", timings.Select(t => t.Camera))} |");
            text.AppendLine($"| --- |{string.Concat(timings.Select(_ => " ---: |"))}");
            foreach (var label in timings.SelectMany(t => t.Times.Passes).Select(pass => pass.Label).Distinct())
                Row(label, times => PassTime(times, label));
            Row("**All passes**", times => times.InPasses);
            Row("Between passes (mostly waiting for the CPU)", times => times.BetweenPasses);
            Row("Frame", times => times.Frame);
            text.AppendLine($"| Triangles drawn, of all | {string.Join(" | ", timings.Select(t =>
                string.Create(CultureInfo.InvariantCulture, $"{t.Meshlets.Triangles:N0} of {t.Meshlets.AllTriangles:N0}")))} |");
            return text.ToString();

            void Row(string name, Func<GpuFrameTimes, double> time) =>
                text.AppendLine($"| {name} | {string.Join(" | ", timings.Select(t =>
                    time(t.Times).ToString("F2", CultureInfo.InvariantCulture)))} |");
        }

        private void SetupParticles(ShotParticles config)
        {
            var p = renderer.Particles;
            p.Clear();
            p.Enabled = true;
            p.Collision = config.Collision;
            p.FlashLights = config.FlashLights;
            if (config.Wind is { } wind) p.Wind = ShotFile.ToVector(wind, p.Wind, "Particle wind");

            foreach (var item in config.Effects ?? [])
            {
                var pos = item.PositionVector;
                var dir = item.DirectionVector;
                if (item.Continuous)
                    p.Add(ParticleEffects.CreateEmitter(item.Kind, pos, dir, item.Scale));
                else
                    p.Burst(item.Kind, pos, dir, item.Scale);
            }
        }

        /// <summary>
        /// One frame. Usually no time passes, so animated lights stay where they start and every run looks the same.
        /// </summary>
        private VirtualFramebuffer.ColorTargetView? Frame(ShotFile shot, f32? deltaOverride = null)
        {
            var dt = deltaOverride ?? shot.FrameSeconds;
            var info = new UpdateInfo(++_frame, dt, _frame * dt);
            uploads.RunFrame();
            camera.Update(info);
            var color = renderer.Render(info, new RenderTarget(gpu.Queue), shot.Width, shot.Height, false);
            retire.Flush();
            return color;
        }
    }
}

/// <summary>What to render: a level, cameras and extra entities. Vectors are arrays of 3 numbers.</summary>
/// <param name="Level">A level name as <c>shot --list</c> shows it, without <c>/level</c>; none for an empty scene.</param>
/// <param name="Document">
/// A <c>.level.json</c> instead, relative to the shot file: shown the way the editor previews it, from cooked models.
/// </param>
/// <param name="Exposure">Multiplies the scene light before tone mapping.</param>
/// <param name="ToneMapper"><c>PbrNeutral</c>, <c>AgX</c> or <c>Clamp</c>.</param>
/// <param name="RenderPath"><c>Deferred</c>, <c>ForwardPlus</c> or <c>VisibilityBuffer</c>; the renderer's default when left out.</param>
/// <param name="EdgeSampling"><c>Automatic</c>, <c>Normal</c> (4 samples per pixel) or <c>Fine</c> (16), of the visibility buffer.</param>
/// <param name="IndirectLighting">
/// For example <c>{ "enabled": false }</c> or <c>{ "radius": 2 }</c>; the renderer's default when left out.
/// </param>
/// <param name="Reflections">
/// For example <c>{ "enabled": true }</c>; the level's, or the renderer's default, when left out.
/// </param>
/// <param name="SunShadows">For example <c>{ "cascadeCount": 2 }</c>; the renderer's default when left out.</param>
/// <param name="Sun">For example <c>{ "timeOfDay": 7.5 }</c>; mid-morning when left out.</param>
/// <param name="SkyLight">For example <c>{ "brightness": 2 }</c>; the renderer's default when left out.</param>
/// <param name="LightShadows">For example <c>{ "lights": 42 }</c>; the renderer's default when left out.</param>
/// <param name="Fog">For example <c>{ "density": 0.05, "color": [1, 0.8, 0.9] }</c>; none when left out.</param>
/// <param name="AutoExposure">For example <c>{ "strength": 1 }</c>; off when left out, so that pictures can be compared.</param>
/// <param name="Bloom">For example <c>{ "strength": 0.1 }</c>; the renderer's default when left out.</param>
/// <param name="DepthOfField">For example <c>{ "enabled": true, "focusDistance": 2.5 }</c>; the level's, or none, when left out.</param>
/// <param name="CameraLook">For example <c>{ "vignette": 0.3, "grain": 0.04 }</c>; the level's, or none, when left out.</param>
/// <param name="MeshDetail">For example <c>{ "pixelError": 0 }</c> for all triangles; the renderer's default when left out.</param>
/// <param name="GpuMemory">For meshes and textures, in megabytes; the renderer's default when left out.</param>
/// <param name="SurfaceView"><c>Levels</c>, <c>Meshlets</c>, <c>Triangles</c> or <c>Loaded</c> colors surfaces by those.</param>
/// <param name="ExtraLights">Lights strewn over the level besides its own.</param>
/// <param name="Colliders">Shows what the level collides with, as lines.</param>
/// <param name="Volumes">Shows its triggers and mood zones, as lines.</param>
/// <param name="FrameSeconds">How much time passes per frame, to measure with lights that move.</param>
/// <param name="OcclusionCulling">False draws what is hidden too, to see what that costs; the picture stays the same.</param>
internal sealed record ShotFile(string? Level, ShotCamera[] Cameras, ShotEntity[]? Entities, u32 Width = 1280,
    u32 Height = 720, f32? Exposure = null, ToneMapper? ToneMapper = null, RenderPath? RenderPath = null,
    IndirectLighting? IndirectLighting = null, SunShadows? SunShadows = null, bool OcclusionCulling = true,
    Sun? Sun = null, SkyLight? SkyLight = null,
    LightShadows? LightShadows = null, i32 ExtraLights = 0, f32 FrameSeconds = 0, Bloom? Bloom = null,
    AutoExposure? AutoExposure = null, Fog? Fog = null, ShotParticles? Particles = null,
    bool Colliders = false, bool Volumes = false, string? Document = null, MeshDetail? MeshDetail = null,
    SurfaceView SurfaceView = SurfaceView.Shaded, u32? GpuMemory = null, Reflections? Reflections = null,
    DepthOfField? DepthOfField = null, CameraLook? CameraLook = null, EdgeSampling EdgeSampling = EdgeSampling.Automatic)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters =
        {
            new JsonStringEnumConverter<ToneMapper>(),
            new JsonStringEnumConverter<RenderPath>(),
            new JsonStringEnumConverter<EdgeSampling>(),
            new JsonStringEnumConverter<SurfaceView>(),
            new JsonStringEnumConverter<DefocusBlur>(),
            new JsonStringEnumConverter<ParticleEffectKind>(),
            new VectorConverter(),
        },
    };

    /// <exception cref="InvalidDataException">The file is valid JSON but not a usable shot.</exception>
    public static ShotFile Load(string path)
    {
        var shot = JsonSerializer.Deserialize<ShotFile>(File.ReadAllText(path), Json)
                   ?? throw new InvalidDataException("The file is empty.");
        if (shot.Cameras is not { Length: > 0 }) throw new InvalidDataException("It has no cameras.");
        if (shot is { Level: not null, Document: not null }) throw new InvalidDataException("It names a level and a document.");
        if (shot.Width == 0 || shot.Height == 0) throw new InvalidDataException("Width and height must be above 0.");
        foreach (var camera in shot.Cameras) _ = (camera.PositionVector, camera.StepVector);
        foreach (var entity in shot.Entities ?? []) _ = (entity.PositionVector, entity.RotationQuaternion, entity.ScaleVector);
        return shot.Document is { } document
            ? shot with { Document = Path.GetFullPath(document, Path.GetDirectoryName(Path.GetFullPath(path))!) }
            : shot;
    }

    private sealed class VectorConverter : JsonConverter<Vector3>
    {
        public override Vector3 Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            ToVector(JsonSerializer.Deserialize<f32[]>(ref reader, options), Vector3.Zero, "A vector");

        public override void Write(Utf8JsonWriter writer, Vector3 value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, (f32[])[value.X, value.Y, value.Z], options);
    }

    internal static Vector3 ToVector(f32[]? values, Vector3 fallback, string what) => values switch
    {
        null => fallback,
        [var x, var y, var z] => new Vector3(x, y, z),
        _ => throw new InvalidDataException($"{what} needs 3 numbers, not {values.Length}."),
    };
}

/// <summary>The shot's camera, and the one it looks at from outside, if any (<see cref="ShotCamera.Observes"/>).</summary>
internal sealed class ShotView(FreeCamera camera) : ICamera
{
    private readonly FreeCamera _observed = new();
    private bool _observes;

    public f32 AspectRatio
    {
        set
        {
            camera.AspectRatio = value;
            _observed.AspectRatio = value;
        }
    }

    public CameraView View => Views.View;
    public CameraViews Views => _observes ? new CameraViews(_observed.View, camera.View) : new CameraViews(camera.View);

    public void Observe(ShotCamera? observed)
    {
        _observes = observed is not null;
        if (observed is null) return;
        _observed.SetPosition(observed.PositionVector);
        _observed.SetLookDirection(observed.Yaw, observed.Pitch);
        _observed.SetFieldOfView(observed.Fov ?? FreeCamera.DefaultFieldOfView);
    }

    public void Update(UpdateInfo info)
    {
    }
}

/// <summary>The level's colliders and volumes as lines, where a shot asks for them.</summary>
internal sealed class ShotLines(IAssetSource assets, Scene scene) : IDebugLineSource
{
    private readonly List<BodyId> _bodies = [];
    private PhysicsWorld? _physics;
    private LevelColliderSet? _level;
    private bool _volumes;

    /// <summary>The document whose lights and volumes are drawn too, where a shot asks for volumes.</summary>
    public LevelShadowSync? Document { get; set; }

    public async Task UseAsync(ShotFile shot)
    {
        (_physics, _level, _volumes) = (null, null, shot.Volumes);
        if (shot.Level is not { } name || !(shot.Colliders || shot.Volumes)) return;
        _level = await LevelColliders.LoadAsync(assets, WorldRoot.Of(name, 0));
        if (!shot.Colliders) return;
        _physics = new PhysicsWorld();
        foreach (var collider in _level.Colliders)
            _physics.CreateBody(new BodyDesc(collider.Shape)
            {
                Type = BodyType.Static, Position = collider.Transform.Position, Rotation = collider.Transform.Rotation,
            });
    }

    public void AddLines(DebugLines lines, in CameraViews camera)
    {
        var from = camera.View.Position;
        if (_physics is { } physics) PhysicsDebugView.AddColliders(lines, physics, from, 100, _bodies);
        if (_volumes) Document?.AddLines(lines, camera);
        if (_volumes) PhysicsDebugView.AddVolumes(lines, _level, scene.CurrentLevelData?.Zones, from);
    }
}

/// <param name="Name">The PNG's file name, without extension.</param>
/// <param name="Yaw">Degrees around the up axis; -90 looks along -Z.</param>
/// <param name="Pitch">Degrees up from the horizon.</param>
/// <param name="Fov">Vertical field of view in degrees; the camera's default if missing.</param>
/// <param name="Observes">
/// Another camera this one looks at from outside: only what that one sees is drawn, and its view as lines.
/// </param>
/// <param name="Step">
/// How far it moves from one frame to the next, for pictures and times of what a moving camera sees. It gets to its
/// position for the picture, and goes on from there while it is timed.
/// </param>
internal sealed record ShotCamera(string Name, f32[] Position, f32 Yaw = -90, f32 Pitch = 0, f32? Fov = null,
    ShotCamera? Observes = null, f32[]? Step = null)
{
    public Vector3 PositionVector => ShotFile.ToVector(Position, default, $"Camera {Name}'s position");
    public Vector3 StepVector => ShotFile.ToVector(Step, default, $"Camera {Name}'s step");
}

/// <param name="Rotation">Yaw, pitch and roll in degrees.</param>
/// <param name="Mesh">An asset key; the built-in cube if missing.</param>
/// <param name="Material">An asset key; the default material if missing.</param>
/// <param name="Animation">Optional skeletal animation clip asset key.</param>
/// <param name="AnimationTime">Initial clip time in seconds.</param>
/// <param name="AnimationSpeed">Playback speed multiplier (default 1).</param>
/// <param name="AnimationLoop">Whether the clip loops (default true).</param>
/// <param name="BlendFrom">Optional second clip asset key blended with <paramref name="Animation"/>.</param>
/// <param name="BlendFromTime">Clip time in seconds for <paramref name="BlendFrom"/>.</param>
/// <param name="BlendWeight">0 = full <paramref name="BlendFrom"/>, 1 = full <paramref name="Animation"/>.</param>
internal sealed record ShotEntity(f32[] Position, f32[]? Rotation, f32[]? Scale, string? Mesh, string? Material,
    string? Animation = null, f32 AnimationTime = 0, f32 AnimationSpeed = 1, bool AnimationLoop = true,
    string? BlendFrom = null, f32 BlendFromTime = 0, f32 BlendWeight = 1)
{
    public Vector3 PositionVector => ShotFile.ToVector(Position, default, "An entity's position");
    public Vector3 ScaleVector => ShotFile.ToVector(Scale, Vector3.One, "An entity's scale");

    public Quaternion RotationQuaternion
    {
        get
        {
            var degrees = ShotFile.ToVector(Rotation, default, "An entity's rotation") * (MathF.PI / 180);
            return Quaternion.CreateFromYawPitchRoll(degrees.X, degrees.Y, degrees.Z);
        }
    }
}

/// <summary>Particle effects spawned and warmed up at 60 Hz for a shot.</summary>
internal sealed record ShotParticles(
    ShotParticleItem[]? Effects,
    f32 WarmupSeconds = 1.5f,
    bool Collision = true,
    f32[]? Wind = null,
    bool FlashLights = true);

internal sealed record ShotParticleItem(
    ParticleEffectKind Kind,
    f32[] Position,
    f32[]? Direction = null,
    f32 Scale = 1f,
    bool Continuous = true)
{
    public Vector3 PositionVector => ShotFile.ToVector(Position, default, $"Particle {Kind}'s position");
    public Vector3 DirectionVector => ShotFile.ToVector(Direction, Vector3.UnitY, $"Particle {Kind}'s direction");
}
