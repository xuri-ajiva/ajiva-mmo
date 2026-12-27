using System.Diagnostics;
using Engine.Common.Core;
using Engine.Common.Core.Systems;

namespace Engine.Server.Core;

/// <summary>
/// Simple system manager that handles initialization and disposal of server systems
/// </summary>
public class ServerSystemManager(ILogger<IAsyncDisposable> logger, ServerMetrics metrics) : ISystemManager
{
    private readonly List<IServerSystem> _systems = [];
    private readonly List<string> _systemNames = [];
    private readonly CancellationTokenSource _cancellationTokenSource = new();

    private bool _isInitialized;
    private bool _disposed;


    /// <inheritdoc />
    public void RegisterSystem<T>(T system) where T : class, IServerSystem
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _systems.Add(system);
        _systemNames.Add(system.GetType().Name);
        logger.LogInformation("Registered system: {System}", system);
    }

    /// <inheritdoc />
    public async Task InitializeAsync()
    {
        if (_isInitialized || _disposed) return;

        logger.LogInformation("Initializing {Count} systems", _systems.Count);

        foreach (var system in _systems)
        {
            try
            {
                await system.InitializeAsync(this, _cancellationTokenSource.Token);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to initialize system: {System}", system);
                throw;
            }
        }

        _isInitialized = true;
        logger.LogInformation("All systems initialized successfully");
    }

    /// <inheritdoc />
    public async Task StartAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        foreach (var system in _systems)
        {
            try
            {
                await system.StartAsync(_cancellationTokenSource.Token);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to start system: {System}", system);
                throw;
            }
        }
    }

    /// <inheritdoc />
    public Task StopAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var stopTasks = _systems.Select(system =>
        {
            try
            {
                return system.StopAsync(_cancellationTokenSource.Token);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to stop system: {System}", system);
                throw;
            }
        });

        return Task.WhenAll(stopTasks);
    }

    /// <inheritdoc />
    public T? GetSystem<T>() where T : class, IServerSystem
    {
        return _systems.OfType<T>().FirstOrDefault();
    }

    /// <inheritdoc />
    public IEnumerable<IServerSystem> GetAllSystems()
    {
        return _systems.AsReadOnly();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        GC.SuppressFinalize(this);

        logger.LogInformation("Disposing system manager");

        await _cancellationTokenSource.CancelAsync();

        var disposeTasks = _systems.Select(async system =>
        {
            try
            {
                switch (system)
                {
                    // ReSharper disable once SuspiciousTypeConversion.Global
                    case IAsyncDisposable asyncDisposable:
                        await asyncDisposable.DisposeAsync();
                        break;
                    // ReSharper disable once SuspiciousTypeConversion.Global
                    case IDisposable disposable:
                        disposable.Dispose();
                        break;
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error disposing system: {System}", system);
            }
        });

        await Task.WhenAll(disposeTasks);

        _cancellationTokenSource.Dispose();
        logger.LogInformation("System manager disposed");
    }

    public void Tick(UpdateInfo info)
    {
        var measure = metrics.MeasuresSystemTicks;
        for (var i = 0; i < _systems.Count; i++)
        {
            var system = _systems[i];
            var started = measure ? Stopwatch.GetTimestamp() : 0;
            using var trace = Instrumentation.NamedTrace(_systemNames[i]);
            try
            {
                system.Tick(info);
                if (measure)
                    metrics.SystemTicked(_systemNames[i], started);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error ticking system: {System}", system);
            }
        }
    }
}