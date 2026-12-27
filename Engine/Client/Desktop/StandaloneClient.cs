using Engine.Client.Core.Config;
using Engine.Client.Desktop;
using Engine.Client.Core.Game;
using Engine.Client.Core.LayerSystem;
using Engine.Common.Core;
using Engine.Common.Core.Config;
using Serilog;
using Serilog.Expressions;
using Serilog.Settings.Configuration;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    DisableDefaults = true,
    ApplicationName = "Ajiva.MMO.Client",
    ContentRootPath = Directory.GetCurrentDirectory(),
});

builder.Configuration
    .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
    .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.json", optional: true,
        reloadOnChange: true)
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
builder.Services.AddSingleton<MouseCapture>();
builder.Services.AddSingleton<DebugPanels>();
builder.Services.AddSingleton(builder.Configuration.GetSection("Window").Get<WindowConfig>() ??
                              new WindowConfig());

var clientConfiguration =
    builder.Configuration.GetSection(nameof(ClientConfiguration)).Get<ClientConfiguration>();
var client = new DesktopClientRunner<DesktopApplication>(builder, clientConfiguration);
var host = builder.Build();
await client.RunAsync(host);