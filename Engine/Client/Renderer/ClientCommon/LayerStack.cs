using System.Reflection;
using System.Runtime.InteropServices;
using Engine.Common.Core;
using Engine.Common.Core.Systems;

namespace Engine.Client.Renderer.ClientCommon;

public class LayerStack : IDisposable, IHostedLifecycleService
{
    private readonly PeriodicUpdater? _periodicUpdater;
    internal readonly List<IAjivaLayer> _layers = [];
    public bool Attached { get; private set; }

    private readonly IServiceScope _scope;
    private readonly PeriodicUpdater.UpdateHandle? _updateHandle;

    public ReadOnlySpan<IAjivaLayer> LayersSpan => CollectionsMarshal.AsSpan(_layers);
    public IReadOnlyList<IAjivaLayer> Layers => _layers;

    private readonly ILogger<LayerStack> _logger;
    private readonly IHostApplicationLifetime? _lifetime;

    /// <summary>How many layers from the first on are attached: fewer than there are when one of them failed.</summary>
    private i32 _attachedLayers;

    public LayerStack(IServiceProvider serviceProvider, ILogger<LayerStack> logger, PeriodicUpdater? periodicUpdater = null,
        IHostApplicationLifetime? lifetime = null)
    {
        _logger = logger;
        _lifetime = lifetime;
        _periodicUpdater = periodicUpdater;
        _scope = serviceProvider.CreateScope();
        _updateHandle = periodicUpdater?.RegisterUpdate(UpdateCycle.Update, Update);
    }

    public void Attach()
    {
        if (Attached) return;
        foreach (var layer in _layers)
        {
            layer.Attach();
            _attachedLayers++;
        }

        Attached = true;
    }

    public void Detach()
    {
        Attached = false;
        foreach (var layer in _layers.Take(_attachedLayers))
        {
            layer.Detach();
        }

        _attachedLayers = 0;
        _layers.Clear();
    }

    public void Update(UpdateInfo info)
    {
        using var trace = Instrumentation.Trace();

        if (!Attached) return;
        foreach (var layer in _layers)
        {
            using (Instrumentation.NamedTrace(layer.GetType().FullName ?? "UnknownLayer"))
                if (layer.Enabled)
                {
                    layer.Update(info);
                }
        }
    }

    public bool DispatchEvent<T>(T data) where T : struct
    {
        using var trace = Instrumentation.NamedTrace($"EventSystem.Dispatch<{typeof(T).Name}>");
        var e = new AjivaEvent<T>(ref data, false);
        foreach (var layer in Layers.OfType<IEventHandler<T>>())
        {
            layer.OnEvent(ref e);
            if (e.Handled)
            {
                return true;
            }
        }

        return false;
    }

    public void PushLayer<T>(T? layer = default) where T : IAjivaLayer
    {
        IAjivaLayer service;
        if (layer is null)
        {
            if (_scope.ServiceProvider.GetService<T>() is IAjivaLayer layerFromService)
            {
                service = layerFromService;
            }
            else
            {
                return;
            }
        }
        else
        {
            service = layer;
        }

        _layers.Add(service);
        if (!Attached) return;
        service.Attach();
        _attachedLayers++;
    }

    public void Dispose()
    {
        _scope.Dispose();
        _updateHandle?.Dispose();
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        if (_periodicUpdater is not null)
            _periodicUpdater.DispatchNowOn(UpdateCycle.Render, AttachOrStop);
        else
            Attach();
        return Task.CompletedTask;
    }

    /// <summary>For the render thread, where nobody hears an exception: a client that can't start ends.</summary>
    private void AttachOrStop()
    {
        try
        {
            Attach();
        }
        catch (Exception e) when (_lifetime is not null)
        {
            _logger.LogCritical(e, "Layer {Layer} failed to start", _layers[_attachedLayers].GetType().Name);
            Environment.ExitCode = 1;
            _lifetime.StopApplication();
        }
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken)
    {
        if (_periodicUpdater is not null)
            _periodicUpdater.DispatchNowOn(UpdateCycle.Render, Detach);
        else
            Detach();
        return Task.CompletedTask;
    }
}