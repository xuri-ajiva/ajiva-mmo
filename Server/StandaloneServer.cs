using Common;
using Common.Config;
using Serilog;
using Server;
using Server.Common.Config;

var builder = Host.CreateApplicationBuilder(args);

Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration.WithoutSerilogFileSinksUnderAspire())
    .Enrich.FromLogContext()
    .WriteTo.OpenTelemetry()
    .MinimumLevel.Verbose()
    .CreateLogger();

builder.AddServiceDefaults();
var serverConfig = builder.Configuration
                       .GetSection(nameof(ServerConfiguration)).Get<ServerConfiguration>()
                   ?? new ServerConfiguration();


var server = new ServerRunner(builder, serverConfig);
var iHost = builder.Build();

await server.RunAsync(iHost);