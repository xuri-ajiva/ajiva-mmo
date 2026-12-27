using Engine.Client.Core;
using Engine.Client.Renderer.ClientCommon;
using Engine.Client.Desktop.Platform;
using Engine.Client.Core.Game;
using Engine.Client.Core.LayerSystem;

namespace Engine.Client.Desktop;

public class DesktopApplication(ILogger<DesktopApplication> logger, LayerStack layerSystem, IEnumerable<IGameLayer> gameLayers) : IApplication
{
    public Task StartingAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("Application starting");
        return Task.CompletedTask;
    }


    public Task StartedAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("Application started");
        return Task.CompletedTask;
    }


    public Task StoppedAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("Application stopped");
        return Task.CompletedTask;
    }

    public Task StoppingAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("Application stopping");
        return Task.CompletedTask;
    }


    public Task StartAsync(CancellationToken cancellationToken)
    {
        layerSystem.PushLayer<WindowingLayer>();
        layerSystem.PushLayer<PlayerInputSystem>();
        foreach (var layer in gameLayers) layerSystem.PushLayer(layer);
        layerSystem.PushLayer<LogWidget>();
        layerSystem.PushLayer<ViewPortRenderer>();
        layerSystem.PushLayer<AjivaImGuiLayer>();
        layerSystem.PushLayer<ClientConnectionLayer>();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}