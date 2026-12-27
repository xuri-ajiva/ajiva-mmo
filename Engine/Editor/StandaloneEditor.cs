using Engine.Client.Audio;
using Engine.Client.Renderer.ClientCommon;
using Engine.Client.Core.Config;
using Engine.Client.Desktop;
using Engine.Client.Desktop.Platform;
using Engine.Editor.Assets;
using Engine.Editor.Documents;
using Engine.Editor.EditorLayers;
using Engine.Editor.EditorLayers.Widgets;
using Engine.Editor.Management;
using Engine.Editor.Shaders;
using Engine.Editor.Shots;
using Engine.Editor.Workspace;
using Engine.Client.Core.Game;
using Engine.Client.Core.LayerSystem;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Config;
using Engine.Common.Core.Networking.Rpc;
using Serilog;
using Serilog.Extensions.Logging;
using Engine.Server.Core.Assets.Cooking;
using Engine.Server.Core.Rpc;
using Serilog.Expressions;
using Serilog.Settings.Configuration;
using WebGpuSharp;

// Subcommands and their options are matched by hand. Once there are more than a few, or they share options, move to a
// command-line library (System.CommandLine) instead of growing this list.
if (args is ["cook", .. var cookArgs])
    return await CookCommand.RunAsync(cookArgs);
if (args is ["cleanup", .. var cleanupArgs])
    return CleanupCommand.Run(cleanupArgs);
if (args is ["shot", .. var shotArgs])
    return await ShotCommand.RunAsync(shotArgs);

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    DisableDefaults = true,
    ApplicationName = "Ajiva.MMO.Client",
    ContentRootPath = Directory.GetCurrentDirectory(),
});

builder.Configuration
    // Defaults the files below can override: GPU times for the render settings window, not rounded by Dawn, a
    // debugger when the GPU device is lost, and no sound until it is asked for.
    .AddInMemoryCollection([
        new($"{GpuOptions.SectionName}:OptionalFeatures:0", nameof(FeatureName.TimestampQuery)),
        new($"{GpuOptions.SectionName}:DisabledToggles:0", "timestamp_quantization"),
        new($"{GpuOptions.SectionName}:{nameof(GpuOptions.LaunchDebuggerOnDeviceLoss)}", "true"),
        new($"{AudioConfiguration.Section}:{nameof(AudioConfiguration.Muted)}", "true"),
    ])
    .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
    .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.json", optional: true, reloadOnChange: true)
    .AddEnvironmentVariables()
    .AddCommandLine(args, new Dictionary<string, string> { [EditorPaths.Argument] = EditorPaths.ConfigurationKey });

LogWidget logWidget = new();

Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration.WithoutSerilogFileSinksUnderAspire(),
        new ConfigurationReaderOptions(typeof(ConsoleLoggerConfigurationExtensions).Assembly,
            typeof(SerilogExpression).Assembly))
    .Enrich.FromLogContext()
    .WriteTo.OpenTelemetry()
    .WriteTo.Sink(logWidget)
//    .MinimumLevel.Verbose()
    .CreateLogger();

if (builder.Configuration[EditorPaths.ConfigurationKey] is { Length: > 0 } folder)
{
    using var logging = new SerilogLoggerFactory(Log.Logger);
    EditorPaths.Open(EditorPaths.ProjectIn(folder), logging.CreateLogger(nameof(EditorPaths)));
}

builder.Configuration.UseLocalClusterKey(builder.Configuration["Assets:Address"], builder.Configuration["ClientConfiguration:ClusterManagerAddress"]);
builder.AddServiceDefaults();
builder.Services.AddSingleton(logWidget);
var window = builder.Configuration.GetSection("Window").Get<WindowConfig>() ?? new WindowConfig();
window.Title = EditorPaths.WindowTitle();
builder.Services.AddSingleton(window);

// The editor works on shader sources and publishes them, unless it runs where there are none.
var shadersFromSource = builder.Configuration.GetValue($"{nameof(ShaderReloadManager)}:Enabled", true);
if (shadersFromSource)
{
    builder.Services.AddService<ShaderReloadManager, IShaderManager>();
    builder.Services.AddService<ShaderReloadPublisher, IShaderReloadListener>();
    builder.Services.AddScoped<ShaderWidgets>();
}

var clientConfiguration = builder.Configuration.GetSection(nameof(ClientConfiguration)).Get<ClientConfiguration>();
var client = new DesktopClientRunner<DesktopApplication>(builder, clientConfiguration);
builder.Services.AddSingleton<EditorSelection>();
builder.Services.AddSingleton<MouseCapture>();
builder.Services.AddSingleton<LiveMode>();
builder.Services.AddSingleton<EditorWorkspace>();
builder.Services.AddSingleton<IViewportHeader>(provider => provider.GetRequiredService<EditorWorkspace>());
builder.Services.AddScoped<EditorLayer>();

// Inner widget implementations reused by the unified panels.
builder.Services.AddScoped<RenderSettingsWidgets>();
builder.Services.AddScoped<ParticleWidgets>();
builder.Services.AddScoped<AssetWidgets>();
builder.Services.AddScoped<AssetBrowserWidgets>();
builder.Services.AddScoped<SourceBrowserView>();
builder.Services.AddScoped<PublishWidgets>();
builder.Services.AddScoped<DestructionWidgets>();
builder.Services.AddScoped<CameraWidgets>();

// Unified 6-panel editor shell (plus Viewport in ViewPortRenderer).
builder.Services.AddScoped<SceneTreePanel>();
builder.Services.AddScoped<IEditorWidget>(p => p.GetRequiredService<SceneTreePanel>());
builder.Services.AddScoped<LiveEntityInspector>();
builder.Services.AddScoped<InspectorPanel>();
builder.Services.AddScoped<IEditorWidget>(p => p.GetRequiredService<InspectorPanel>());
builder.Services.AddScoped<IEditorWidget, AssetHubPanel>();
builder.Services.AddScoped<IEditorWidget, RenderingPanel>();
builder.Services.AddScoped<IEditorWidget, LiveToolsPanel>();
builder.Services.AddScoped<IEditorWidget, DiagnosticsPanel>();
builder.Services.AddScoped<IEditorWidget, MaterialPanel>();
builder.Services.AddScoped<LiveGravityGunTarget>();
builder.Services.AddScoped<LiveEntityTools>();
builder.Services.AddScoped<EditorDocumentManager>();
builder.Services.AddScoped<IEditorWidget>(p => p.GetRequiredService<EditorDocumentManager>());

builder.Services.AddAssetPublishing();
builder.Services.AddSingleton<SessionPublisher>();
builder.Services.AddSingleton<ShaderPublisher>();
builder.Services.AddService<SourcePublisher>();
builder.Services.AddService<ManagementClient>();
builder.Services.AddAsRpcSystem<IClusterMapListener, ManagementClient>();
builder.Services.AddAsRpcSystem<ISpawnCoordinator, ManagementClient>();
builder.Services.AddClusterObservationProxy();
builder.Services.AddClusterControlProxy();
builder.Services.AddWorkerSpawnProxy();
builder.Services.AddWorkerDiagnosticsProxy();
var host = builder.Build();
var stack = host.Services.GetRequiredService<LayerStack>();
stack.PushLayer<EditorLayer>();
await client.RunAsync(host);
return 0;
