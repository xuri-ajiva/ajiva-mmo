using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Engine.Client.Audio;
using Engine.Client.Browser;
using Engine.Client.Renderer.ClientCommon;
using Engine.Client.Core.Game;
using Engine.Client.Core.Networking;
using Engine.Client.Renderer;
using Engine.Client.Renderer.Instancing;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Renderers;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Config;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Networking.Transport.WebSocket;
using Engine.Common.Core.Rpc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WebGpuSharp;

[assembly: SupportedOSPlatform("browser")]

const string canvasSelector = "#canvas";

// Renderer, ECS game logic, asset client (in-memory cache over WebSocket), LayerStack + FreeCamera, and WebSocket Link.
var verbose = args.Any(a =>
    a.Equals("debug", StringComparison.OrdinalIgnoreCase) ||
    a.Equals("--debug", StringComparison.OrdinalIgnoreCase) ||
    a.StartsWith("debug=", StringComparison.OrdinalIgnoreCase));
var logLevel = verbose ? LogLevel.Debug : LogLevel.Information;
var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
builder.Logging
    .SetMinimumLevel(logLevel)
    .AddProvider(new BrowserConsoleLoggerProvider(logLevel));
builder.Services.AddMetrics();
builder.Services.AddSingleton(new Instrumentation("Engine.Client.Browser", "1.0.0"));
builder.Services.AddSingleton(new ClientConfiguration { AutoConnect = false });
builder.Services.AddLink(link => link.AddWebSocket());

var assetUrl = PageInterop.GetInitialAssetUrl();
builder.Services.AddAssetClient(new AssetClientConfiguration
{
    Address = string.IsNullOrWhiteSpace(assetUrl) ? null : assetUrl,
    CacheFolder = null, // Browser has no local disk store; keep blobs in memory.
});

builder.Services.AddSingleton(new GpuOptions { SurfaceColorDepth = SurfaceColorDepth.EightBit });
builder.Services.AddWebGpu(builder.Configuration, [.. DawnFeatures.ForMultiThreadedDevice, FeatureName.TextureCompressionBC]);
builder.Services.AddService<ResourceManager>();
builder.Services.AddSingleton<CompiledShaderManager>();
if (string.IsNullOrWhiteSpace(assetUrl))
    builder.Services.AddSingleton<IShaderManager>(sp => sp.GetRequiredService<CompiledShaderManager>());
else
    builder.Services.AddService<AssetShaderManager, IShaderManager>();
builder.Services.AddSingleton<Scene>();
builder.Services.AddSingleton<NClientEcsWorld>();
builder.Services.AddSingleton<ClientGameLogic>();
builder.Services.AddSingleton<BrowserProxyEndpointResolver>();
builder.Services.AddSingleton<IGameServerEndpointResolver>(sp => sp.GetRequiredService<BrowserProxyEndpointResolver>());
builder.Services.AddService<ClientNetworkManager>();
builder.Services.AddAsRpcSystem<IGatewayClient, ClientNetworkManager>();
builder.Services.AddAsRpcSystem<IWorldStream, ClientNetworkManager>();
builder.Services.AddAsRpcSystem<ILatencyClient, ClientNetworkManager>();
builder.Services.AddAsRpcSystem<INetworkLatencyClient, ClientNetworkManager>();
builder.Services.AddGatewayProxy();
builder.Services.AddAsRpcSystem<IGatewayClockClient, ClientNetworkManager>();
builder.Services.AddGatewayClockProxy();
builder.Services.AddPlayerInputProxy();
builder.Services.AddLatencyProxy();
builder.Services.AddNetworkLatencyProxy();
builder.Services.AddDestructionProxy();

builder.Services.AddSingleton<IRenderableInstanceCollectionBuilder, UnifiedRenderableInstanceCollectionBuilder>();
builder.Services.AddSingleton<ICamera, FreeCamera>();
builder.Services.AddService<LayerStack>();
builder.Services.AddSingleton<PlayerInputSystem>();
builder.Services.AddSingleton<BrowserInputBridge>();
builder.Services.AddSingleton<Instanced3dDeferredRenderer>();
if (BrowserAudioBackend.IsSupported) builder.Services.AddAudio<BrowserAudioBackend>(builder.Configuration);
else builder.Services.AddSingleton<IAudio, NoAudio>();
builder.Services.AddSingleton<SoundAssets>();
builder.Services.AddSingleton<BrowserRenderLoop>();

using var host = builder.Build();
await host.StartAsync();
try
{
    var loop = host.Services.GetRequiredService<BrowserRenderLoop>();
    if (args.Contains("audiotest")) _ = TestAudioAsync(host.Services);
    await loop.RunAsync(canvasSelector);
}
finally
{
    await host.StopAsync();
}

// Plays the test sounds after the first click, with ?arg=audiotest.
static async Task TestAudioAsync(IServiceProvider services)
{
    var logger = services.GetRequiredService<ILogger<AudioPlayer>>();
    if (services.GetService<AudioPlayer>() is not { } player) return;
    while (player.Stats is null) await Task.Delay(100);
    var listener = CameraListener.Of(services.GetRequiredService<ICamera>().View);
    await AudioTest.RunAsync(player, listener, what => logger.LogInformation("{What} | {Stats}", what, player.Stats), default);
    logger.LogInformation("Audio test done | {Stats}", player.Stats);
}

namespace Engine.Client.Browser
{
    /// <summary>Functions <c>wwwroot/main.js</c> registers with <c>setModuleImports</c> before Main runs.</summary>
    internal static partial class PageInterop
    {
        public const string ModuleName = "main.js";

        [JSImport("getCanvas", ModuleName)]
        public static partial JSObject GetCanvas(string selector);

        /// <summary>The canvas's CSS size times the device pixel ratio: the backing size it should have.</summary>
        [JSImport("pixelWidth", ModuleName)]
        public static partial int PixelWidth(JSObject canvas);

        [JSImport("pixelHeight", ModuleName)]
        public static partial int PixelHeight(JSObject canvas);

        /// <summary>Resolves on the next <c>requestAnimationFrame</c> with its timestamp in milliseconds.</summary>
        [JSImport("nextAnimationFrame", ModuleName)]
        [return: JSMarshalAs<JSType.Promise<JSType.Number>>]
        public static partial Task<double> NextAnimationFrame();

        /// <summary>Drains queued mouse events packed as 6 doubles each: [type, button, x, y, deltaX, deltaY].</summary>
        [JSImport("drainMouseEvents", ModuleName)]
        public static partial double[] DrainMouseEvents();

        /// <summary>Drains queued keyboard events packed as 3 ints each: [ajivaKey, modifiers, eventType].</summary>
        [JSImport("drainKeyEvents", ModuleName)]
        public static partial int[] DrainKeyEvents();

        /// <summary>Initial WebSocket gateway URL (from <c>?gateway=...</c> or the default local proxy).</summary>
        [JSImport("getInitialGatewayUrl", ModuleName)]
        public static partial string GetInitialGatewayUrl();

        /// <summary>Initial WebSocket asset server URL (from <c>?assets=...</c> or derived from the proxy origin).</summary>
        [JSImport("getInitialAssetUrl", ModuleName)]
        public static partial string GetInitialAssetUrl();

        /// <summary>Returns the gateway URL requested by the Connect button since the last frame, or <c>null</c>.</summary>
        [JSImport("takeConnectRequest", ModuleName)]
        public static partial string? TakeConnectRequest();

        /// <summary>True if the Disconnect button was clicked since the last frame.</summary>
        [JSImport("takeDisconnectRequest", ModuleName)]
        public static partial bool TakeDisconnectRequest();

        /// <summary>Updates the browser HUD with live connection and ECS metrics.</summary>
        [JSImport("setConnectionHud", ModuleName)]
        public static partial void SetConnectionHud(string gatewayState, int connectedServers, int totalServers,
            int entityCount, double rttMs, string detail);
    }
}
