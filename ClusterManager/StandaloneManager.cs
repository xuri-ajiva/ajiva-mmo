using Common;
using Common.Config;
using Serilog;
using ClusterManager;
using ClusterManager.Net;
using Common.Networking.Rpc;
using Common.Rpc;
using Server.Common.Config;
using Server.Common.Rpc;

var builder = Host.CreateApplicationBuilder(args);

Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration.WithoutSerilogFileSinksUnderAspire())
    .Enrich.FromLogContext()
    .WriteTo.OpenTelemetry()
    .MinimumLevel.Verbose()
    .CreateLogger();

builder.AddServiceDefaults();

var serverConfig = builder.Configuration
                       .GetSection(nameof(ClusterConfiguration)).Get<ClusterConfiguration>()
                   ?? new ClusterConfiguration { ManagementPort = 9999, EntryPort = 7777 };

var services = builder.Services;

services.AddSingleton(serverConfig);

services.AddSingleton<ClusterMapService>();
services.AddSingleton<ClusterMetrics>();
services.AddService<GatewayServer>();
services.AddAsRpcSystem<IGateway, GatewayServer>();
services.AddAsRpcSystem<IGatewayClock, GatewayServer>();
services.AddGatewayClientProxy();
services.AddGatewayClockClientProxy();
services.AddService<ClusterServer>();
services.AddClusterWorkerProxy();
services.AddClusterMapListenerProxy();
services.AddClusterClockListenerProxy();
var iHost = builder.Build();

await iHost.RunAsync();