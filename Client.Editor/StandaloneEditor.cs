using Client.Common;
using Client.Config;
using Client.Desktop;
using Client.Desktop.Platform;
using Client.Editor.Assets;
using Client.Editor.EditorLayers;
using Client.Editor.EditorLayers.Widgets;
using Client.Editor.Management;
using Client.Editor.Shots;
using Client.Editor.Workspace;
using Client.LayerSystem;
using Client.WebGpu;
using Client.Wgsl;
using Common;
using Common.Assets;
using Common.Config;
using Common.Networking.Rpc;
using Serilog;
using Server.Common.Assets.Cooking;
using Server.Common.Rpc;
using Serilog.Expressions;
using Serilog.Settings.Configuration;
using WebGpuSharp;

// Subcommands and their options are matched by hand. Once there are more than a few, or they share options, move to a
// command-line library (System.CommandLine) instead of growing this list.
if (args is ["cook", .. var cookArgs])
    return await CookCommand.RunAsync(cookArgs);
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
    // Defaults the files below can override: GPU times for the render settings window, not rounded by Dawn.
    .AddInMemoryCollection([
        new($"{GpuOptions.SectionName}:OptionalFeatures:0", nameof(FeatureName.TimestampQuery)),
        new($"{GpuOptions.SectionName}:DisabledToggles:0", "timestamp_quantization"),
    ])
    .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
    .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.json", optional: true, reloadOnChange: true)
    .AddEnvironmentVariables()
    .AddCommandLine(args);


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

builder.AddServiceDefaults();
builder.Services.AddSingleton(logWidget);
builder.Services.AddSingleton(builder.Configuration.GetSection("Window").Get<WindowConfig>() ?? new WindowConfig());

// The editor works on shader sources and publishes them; configuration can still turn that off.
var clientConfiguration = new ClientConfiguration { ShadersFromSource = true };
builder.Configuration.GetSection(nameof(ClientConfiguration)).Bind(clientConfiguration);
var client = new DesktopClientRunner<DesktopApplication>(builder, clientConfiguration);
builder.Services.AddSingleton<EditorWorkspace>();
builder.Services.AddSingleton<IViewportHeader>(provider => provider.GetRequiredService<EditorWorkspace>());
builder.Services.AddScoped<EditorLayer>();
builder.Services.AddScoped<IEditorWidget, NetworkWidgets>();
builder.Services.AddScoped<IEditorWidget, EntityWidgets>();
builder.Services.AddScoped<IEditorWidget, RenderSettingsWidgets>();
builder.Services.AddScoped<IEditorWidget, ParticleWidgets>();
if (clientConfiguration.ShadersFromSource)
    builder.Services.AddScoped<IEditorWidget, ShaderWidgets>();
builder.Services.AddScoped<IEditorWidget, AssetWidgets>();
builder.Services.AddScoped<IEditorWidget, AssetBrowserWidgets>();
builder.Services.AddScoped<IEditorWidget, PublishWidgets>();
builder.Services.AddScoped<IEditorWidget, DestructionWidgets>();
builder.Services.AddScoped<IEditorWidget, CameraWidgets>();
builder.Services.AddAssetPublishing();
builder.Services.AddSingleton<SessionPublisher>();
builder.Services.AddSingleton<ShaderPublisher>();
builder.Services.AddService<SourcePublisher>();
builder.Services.AddService<ShaderReloadPublisher, IShaderReloadListener>();
builder.Services.AddService<ManagementClient>();
builder.Services.AddAsRpcSystem<IClusterMapListener, ManagementClient>();
builder.Services.AddAsRpcSystem<ISpawnCoordinator, ManagementClient>();
builder.Services.AddClusterObservationProxy();
builder.Services.AddWorkerSpawnProxy();
builder.Services.AddWorkerDiagnosticsProxy();
var host = builder.Build();
var stack = host.Services.GetRequiredService<LayerStack>();
stack.PushLayer<EditorLayer>();
await client.RunAsync(host);
return 0;
