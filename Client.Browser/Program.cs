using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Client.Browser;
using Client.Renderer;
using Client.Renderer.Instancing;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Renderers;
using Client.Renderer.Resources;
using Client.WebGpu;
using Client.Wgsl;
using Common;
using Common.Ecs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WebGpuSharp;

[assembly: SupportedOSPlatform("browser")]

const string canvasSelector = "#canvas";

// The renderer and its resources, without SDL, ImGui, RmlUi, networking or shader hot reload.
var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
builder.Logging
    .SetMinimumLevel(LogLevel.Debug)
    .AddProvider(new BrowserConsoleLoggerProvider(LogLevel.Debug));
builder.Services.AddMetrics();
builder.Services.AddSingleton(new GpuOptions { SurfaceColorDepth = SurfaceColorDepth.EightBit });
builder.Services.AddWebGpu(builder.Configuration, DawnFeatures.ForMultiThreadedDevice);
builder.Services.AddService<ResourceManager>();
builder.Services.AddSingleton<IShaderManager, CompiledShaderManager>();
builder.Services.AddSingleton<ModelHelper>();
builder.Services.AddSingleton<Scene>();
builder.Services.AddSingleton<NClientEcsWorld>();
builder.Services.AddSingleton<IRenderableInstanceCollectionBuilder, UnifiedRenderableInstanceCollectionBuilder>();
builder.Services.AddSingleton<ICamera, OrbitCamera>();
builder.Services.AddSingleton<Instanced3dDeferredRenderer>();
builder.Services.AddSingleton<BrowserRenderLoop>();

using var host = builder.Build();
await host.StartAsync();
try
{
    var loop = host.Services.GetRequiredService<BrowserRenderLoop>();
    await loop.RunAsync(canvasSelector);
}
finally
{
    await host.StopAsync();
}

namespace Client.Browser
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

        /// <summary>Pointer drag distance in CSS pixels since the last call.</summary>
        [JSImport("takePointerDeltaX", ModuleName)]
        public static partial double TakePointerDeltaX();

        [JSImport("takePointerDeltaY", ModuleName)]
        public static partial double TakePointerDeltaY();

        /// <summary>Wheel distance in pixels since the last call; positive scrolls away.</summary>
        [JSImport("takeWheelDelta", ModuleName)]
        public static partial double TakeWheelDelta();
    }
}
