using System.Numerics;
using System.Runtime.InteropServices.JavaScript;
using Client.Game;
using Client.Networking;
using Client.Renderer;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Renderers;
using Client.WebGpu;
using Common;
using Common.Systems;
using WebGpuSharp;

namespace Client.Browser;

/// <summary>
/// Drives the deferred renderer, Link packet polling, and <see cref="ClientGameLogic"/> from
/// <c>requestAnimationFrame</c>. The browser runs .NET on its main thread, so this loop never blocks.
/// </summary>
internal sealed class BrowserRenderLoop(
    GpuContextHost gpuHost,
    GpuOptions options,
    GpuRetireQueue retireQueue,
    Scene scene,
    ICamera camera,
    Instanced3dDeferredRenderer renderer,
    ClientGameLogic gameLogic,
    ClientNetworkManager networkManager,
    BrowserProxyEndpointResolver endpointResolver,
    ILogger<BrowserRenderLoop> logger,
    ILogger<GpuSurface> surfaceLogger)
{
    private CancellationTokenSource? _connectCts;
    private string _statusDetail = "Not connected";
    private Vector3 _lastSentPosition;
    private Quaternion _lastSentRotation;
    private bool _sentInitialMove;
    private i32 _lastConnectedServers;

    /// <summary>Renders until the GPU device is lost. Returns with the renderer torn down.</summary>
    public async Task RunAsync(string canvasSelector)
    {
        var context = gpuHost.Context;
        using var canvas = PageInterop.GetCanvas(canvasSelector);
        using var surface = new GpuSurface(context, new SurfaceSource.HtmlCanvas(canvasSelector), options,
            surfaceLogger, "Canvas", TextureUsage.RenderAttachment | TextureUsage.CopyDst);

        scene.LoadProceduralLevel();
        renderer.Initiallize();
        networkManager.ServerListChanged += OnServerListChanged;
        StartConnect(PageInterop.GetInitialGatewayUrl());

        try
        {
            logger.LogInformation("Rendering the scene to {Selector} as {Format}", canvasSelector, surface.Format);
            var startMs = await PageInterop.NextAnimationFrame();
            var lastMs = startMs;
            u64 frames = 0;
            while (!context.IsLost)
            {
                var nowMs = await PageInterop.NextAnimationFrame();
                var info = new UpdateInfo(++frames, (f32)((nowMs - lastMs) / 1000), (f32)((nowMs - startMs) / 1000));
                lastMs = nowMs;

                HandleHudCommands();
                networkManager.Poll();
                gameLogic.Update(info);
                RenderFrame(info, context, surface, canvas);
                SyncPlayerMovement();
                if (frames % 10 == 0)
                    PushHud();

                retireQueue.Flush();
            }

            logger.LogCritical("GPU device lost; stopped rendering");
        }
        finally
        {
            networkManager.ServerListChanged -= OnServerListChanged;
            CancelConnect();
            renderer.Teardown();
            scene.UnloadLevel();
            retireQueue.Flush();
        }
    }

    private void HandleHudCommands()
    {
        if (PageInterop.TakeDisconnectRequest())
        {
            _ = DisconnectAllAsync();
            return;
        }

        if (PageInterop.TakeConnectRequest() is { Length: > 0 } requestedUrl)
            StartConnect(requestedUrl);
    }

    private void StartConnect(string gatewayUrl)
    {
        CancelConnect();
        _connectCts = new CancellationTokenSource();
        var ct = _connectCts.Token;
        endpointResolver.SetFromGatewayUrl(gatewayUrl);
        _ = ConnectGatewayAsync(gatewayUrl, ct);
    }

    private async Task ConnectGatewayAsync(string gatewayUrl, CancellationToken ct)
    {
        _statusDetail = $"Connecting to {gatewayUrl}...";
        PushHud();
        try
        {
            await networkManager.DisconnectGame();
            await networkManager.Gateway.ConnectOnceAsync(gatewayUrl, ct);
            if (networkManager.Gateway.IsConnected)
            {
                _statusDetail = $"Joined via {gatewayUrl}";
                logger.LogInformation("Connected to gateway via {GatewayUrl}", gatewayUrl);
            }
            else
            {
                _statusDetail = $"Gateway closed ({networkManager.Gateway.LastDisconnect})";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e)
        {
            _statusDetail = $"Connect failed: {e.GetBaseException().Message}";
            logger.LogWarning(e, "Failed to connect to gateway at {GatewayUrl}", gatewayUrl);
        }

        PushHud();
    }

    private void OnServerListChanged(string[] endpoints)
    {
        _sentInitialMove = false;
        _statusDetail = endpoints.Length == 0
            ? "Connected to gateway (no ready game servers yet)"
            : $"Connecting to {endpoints.Length} game server(s)...";
        PushHud();

        var ct = _connectCts?.Token ?? CancellationToken.None;
        _ = ConnectServersAsync(endpoints, ct);
    }

    private async Task ConnectServersAsync(string[] endpoints, CancellationToken ct)
    {
        foreach (var endpoint in endpoints)
        {
            if (ct.IsCancellationRequested) return;
            await networkManager.ConnectGame(endpoint, ct);
        }

        if (!ct.IsCancellationRequested)
        {
            _statusDetail = networkManager.ConnectedGameServerCount > 0
                ? $"Streaming from {networkManager.ConnectedGameServerCount}/{endpoints.Length} server(s)"
                : "No game servers reachable";
            PushHud();
        }
    }

    private async Task DisconnectAllAsync()
    {
        CancelConnect();
        _statusDetail = "Disconnecting...";
        PushHud();
        await networkManager.DisconnectGame();
        await networkManager.Gateway.DisconnectGateway();
        _sentInitialMove = false;
        _statusDetail = "Disconnected";
        PushHud();
    }

    private void CancelConnect()
    {
        if (_connectCts is null) return;
        _connectCts.Cancel();
        _connectCts.Dispose();
        _connectCts = null;
    }

    private void SyncPlayerMovement()
    {
        var connectedCount = networkManager.ConnectedGameServerCount;
        if (connectedCount == 0)
        {
            _lastConnectedServers = 0;
            return;
        }

        var cameraPosition = camera.Position;
        var cameraRotation = Quaternion.CreateFromRotationMatrix(camera.ViewMatrix);
        var serverAdded = connectedCount != _lastConnectedServers;
        _lastConnectedServers = connectedCount;

        if (!_sentInitialMove || serverAdded
            || Vector3.Distance(_lastSentPosition, cameraPosition) > 0.05f
            || Quaternion.Dot(_lastSentRotation, cameraRotation) < 0.9995f)
        {
            networkManager.SendPlayerUpdate(cameraPosition, cameraRotation);
            _lastSentPosition = cameraPosition;
            _lastSentRotation = cameraRotation;
            _sentInitialMove = true;
        }
    }

    private void PushHud()
    {
        PageInterop.SetConnectionHud(
            networkManager.Gateway.State.ToString(),
            networkManager.ConnectedGameServerCount,
            networkManager.GameServerEndpoints.Length,
            gameLogic.EntityCount,
            networkManager.LastRtt.TotalMilliseconds,
            _statusDetail);
    }

    private void RenderFrame(UpdateInfo info, GpuContext context, GpuSurface surface, JSObject canvas)
    {
        camera.Update(info);
        renderer.Update(info);

        var width = (u32)PageInterop.PixelWidth(canvas);
        var height = (u32)PageInterop.PixelHeight(canvas);
        if (!surface.TryAcquireFrame(width, height, out var frame)) return;
        using (frame)
        {
            if (renderer.Render(info, new RenderTarget(context.Queue), frame.Width, frame.Height, false) is not
                { } color)
                return;

            if (color.Tex.GetFormat() != frame.Format)
                throw new GpuUnavailableException(
                    $"The scene renders {color.Tex.GetFormat()} but the canvas wants {frame.Format}; copying needs " +
                    "the same format, so this browser needs a blit pass.");

            using var commands = context.Device.CreateCommandEncoder(new CommandEncoderDescriptor
                { Label = "CopySceneToCanvas" });
            commands.CopyTextureToTexture(
                new TexelCopyTextureInfo { Texture = color.Tex },
                new TexelCopyTextureInfo { Texture = frame.Texture },
                new Extent3D(frame.Width, frame.Height, 1));
            commands.FinishAndSubmit(context.Queue);
            frame.Present();
        }
    }
}
