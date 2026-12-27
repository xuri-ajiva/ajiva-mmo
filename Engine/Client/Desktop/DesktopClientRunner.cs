using Engine.Client.Core;
using System.Diagnostics.CodeAnalysis;
using Engine.Client.Audio;
using Engine.Client.Renderer.ClientCommon;
using Engine.Common.Core.Config;
using Engine.Client.Desktop.Platform;
using Engine.Client.Core.Game;
using Engine.Client.Renderer;
using Engine.Client.Renderer.Renderers;
using Engine.Common.Core;
using Engine.Common.Core.Systems;

namespace Engine.Client.Desktop;

public class
    DesktopClientRunner<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        TApp> : ClientRunner<TApp>
    where TApp : class, IApplication
{
    public DesktopClientRunner(IHostApplicationBuilder builder, ClientConfiguration? clientConfiguration) : base(
        builder, clientConfiguration)
    {
        var services = builder.Services;
        services.AddAudioDevice(builder.Configuration);
        services.AddHostedService<CameraListener>();
        services.AddSingleton<SoundAssets>();
        services.AddSingleton<PlatformSystem>();
        services.AddService<AjivaImGuiLayer>();
        services.AddService<WindowingLayer>();
        services.AddService<ImGuiPlatform>();
        services.AddService<SurfaceManager, ISurfaceManager>();
        services.AddService<ViewPortRenderer>();
    }

    protected override async Task RunAsync(IHost app, IServiceScope root)
    {
        var services = root.ServiceProvider;

        var platform = services.GetRequiredService<PlatformSystem>();
        var updater = services.GetRequiredService<PeriodicUpdater>();
        updater.DispatchNowOn(UpdateCycle.Render, () => platform.Init());
        await base.RunAsync(app, root);
        updater.DispatchNowOn(UpdateCycle.Render, () => platform.Shutdown());
    }
}