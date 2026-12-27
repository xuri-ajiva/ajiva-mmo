using System.Numerics;
using System.Runtime.InteropServices.JavaScript;
using Engine.Client.Audio;
using Engine.Client.Renderer.ClientCommon;
using Engine.Client.Core.Game;
using Engine.Client.Core.Networking;
using Engine.Client.Renderer;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Pipelines;
using Engine.Client.Renderer.Renderers;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Systems;
using WebGpuSharp;

namespace Engine.Client.Browser;

/// <summary>
/// Drives the deferred renderer, GPU upload/retire stages, DOM event draining, <see cref="LayerStack"/>, Link packet
/// polling, and <see cref="ClientGameLogic"/> from <c>requestAnimationFrame</c>. The browser runs .NET on its main
/// thread, so this loop never blocks.
/// </summary>
internal sealed class BrowserRenderLoop(
    GpuContextHost gpuHost,
    GpuOptions options,
    GpuRetireQueue retireQueue,
    GpuUploadQueue uploadQueue,
    Scene scene,
    ICamera camera,
    IAudio audio,
    LayerStack layerStack,
    PlayerInputSystem playerInput,
    BrowserInputBridge inputBridge,
    Instanced3dDeferredRenderer renderer,
    ResourceManager loader,
    IShaderManager shaderManager,
    ClientGameLogic gameLogic,
    ClientNetworkManager networkManager,
    BrowserProxyEndpointResolver endpointResolver,
    ILogger<BrowserRenderLoop> logger,
    ILogger<GpuSurface> surfaceLogger)
{
    private CancellationTokenSource? _connectCts;
    private string _statusDetail = "Not connected";
    private BlitPipeline? _blitPipeline;

    /// <summary>Renders until the GPU device is lost. Returns with the renderer torn down.</summary>
    public async Task RunAsync(string canvasSelector)
    {
        var context = gpuHost.Context;
        using var canvas = PageInterop.GetCanvas(canvasSelector);
        using var surface = new GpuSurface(context, new SurfaceSource.HtmlCanvas(canvasSelector), options,
            surfaceLogger, "Canvas", TextureUsage.RenderAttachment | TextureUsage.CopyDst);

        if (camera is FreeCamera freeCamera)
        {
            freeCamera.SetPosition(new Vector3(0, 2, 3));
            freeCamera.SetLookDirection(-90, 0);
        }

        layerStack.PushLayer(playerInput);
        layerStack.Attach();
        if (scene.Assets is null)
            scene.LoadProceduralLevel();
        // Kick off the WebSocket handshake before pipeline compilation so network I/O overlaps shader setup;
        // single-threaded wasm resumes ConnectGatewayAsync only after Initiallize returns and awaits the first frame.
        networkManager.ServerListChanged += OnServerListChanged;
        StartConnect(PageInterop.GetInitialGatewayUrl());
        renderer.Initiallize();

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
                inputBridge.Drain(layerStack);
                networkManager.Poll();
                gameLogic.Update(info);
                layerStack.Update(info);
                audio.SetListener(CameraListener.Of(camera.View));
                uploadQueue.RunFrame();
                RenderFrame(info, context, surface, canvas);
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
            layerStack.Detach();
            _blitPipeline?.Dispose();
            _blitPipeline = null;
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

    private static readonly TimeSpan InitialGatewayRetryDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan MaxGatewayRetryDelay = TimeSpan.FromSeconds(5);

    private async Task ConnectGatewayAsync(string gatewayUrl, CancellationToken ct)
    {
        var retryDelay = InitialGatewayRetryDelay;
        while (!ct.IsCancellationRequested)
        {
            _statusDetail = $"Connecting to {gatewayUrl}...";
            PushHud();

            try
            {
                await networkManager.DisconnectGame();
                await networkManager.Gateway.DisconnectGateway();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }

            var disconnected = new TaskCompletionSource<LinkDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnDisconnected(LinkPeer _, LinkDisconnectInfo info) => disconnected.TrySetResult(info);
            networkManager.Gateway.Disconnected += OnDisconnected;
            try
            {
                try
                {
                    await networkManager.Gateway.ConnectOnceAsync(gatewayUrl, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    _statusDetail = $"Connect failed ({e.GetBaseException().Message}); retrying...";
                    logger.LogWarning(e, "Failed to connect to gateway at {GatewayUrl}; retrying in {Delay}", gatewayUrl, retryDelay);
                    PushHud();
                    await Task.Delay(retryDelay, ct);
                    retryDelay = TimeSpan.FromMilliseconds(Math.Min(retryDelay.TotalMilliseconds * 2, MaxGatewayRetryDelay.TotalMilliseconds));
                    continue;
                }

                if (!networkManager.Gateway.IsConnected)
                {
                    _statusDetail = $"Gateway closed ({networkManager.Gateway.LastDisconnect}); retrying...";
                    PushHud();
                    await Task.Delay(retryDelay, ct);
                    retryDelay = TimeSpan.FromMilliseconds(Math.Min(retryDelay.TotalMilliseconds * 2, MaxGatewayRetryDelay.TotalMilliseconds));
                    continue;
                }

                retryDelay = InitialGatewayRetryDelay;
                _statusDetail = $"Joined via {gatewayUrl}";
                logger.LogInformation("Connected to gateway via {GatewayUrl}", gatewayUrl);
                PushHud();

                var info = await disconnected.Task.WaitAsync(ct);
                if (info.Reason == LinkDisconnectReason.LocalClose)
                    return;

                _statusDetail = $"Gateway lost ({info}); reconnecting...";
                logger.LogWarning("Gateway connection lost ({Reason}); reconnecting in {Delay}", info, retryDelay);
                PushHud();
                await Task.Delay(retryDelay, ct);
                retryDelay = TimeSpan.FromMilliseconds(Math.Min(retryDelay.TotalMilliseconds * 2, MaxGatewayRetryDelay.TotalMilliseconds));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            finally
            {
                networkManager.Gateway.Disconnected -= OnDisconnected;
            }
        }
    }

    private void OnServerListChanged(string[] endpoints)
    {
        _statusDetail = endpoints.Length == 0
            ? "Connected to gateway (no ready game servers yet)"
            : $"Connecting to {endpoints.Length} game server(s)...";
        PushHud();

        var ct = _connectCts?.Token ?? CancellationToken.None;
        _ = ConnectServersAsync(endpoints, ct);
    }

    private async Task ConnectServersAsync(string[] endpoints, CancellationToken ct)
    {
        try
        {
            if (endpoints.Length > 0 && !ct.IsCancellationRequested)
                await Task.WhenAll(endpoints.Select(endpoint => networkManager.ConnectGame(endpoint, ct)));
        }
        catch (Exception e)
        {
            logger.LogError(e, "Could not connect to the game servers");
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

    private void PushHud()
    {
        var pos = camera.View.Position;
        var levelText = scene.AssetLevel is { } level
            ? level.Phase == LevelLoadPhase.Streaming
                ? $" | Level: {level.Level} ({level.Uploads - scene.PendingUploads}/{level.Uploads})"
                : level.Error is { Length: > 0 } err
                    ? $" | Level: {level.Level} ({level.Phase}: {err})"
                    : $" | Level: {level.Level} ({level.Phase}, {level.Draws} draws)"
            : string.Empty;
        var detail = $"{_statusDetail}{levelText} | Network RTT {networkManager.LastNetworkRtt.TotalMilliseconds:F1} ms" +
                     $" | Pos ({pos.X:F1}, {pos.Y:F1}, {pos.Z:F1})";
        PageInterop.SetConnectionHud(
            networkManager.Gateway.State.ToString(),
            networkManager.ConnectedGameServerCount,
            networkManager.GameServerEndpoints.Length,
            gameLogic.EntityCount,
            networkManager.LastRtt.TotalMilliseconds,
            detail);
    }

    private void RenderFrame(UpdateInfo info, GpuContext context, GpuSurface surface, JSObject canvas)
    {
        var width = (u32)PageInterop.PixelWidth(canvas);
        var height = (u32)PageInterop.PixelHeight(canvas);
        if (!surface.TryAcquireFrame(width, height, out var frame)) return;
        using (frame)
        {
            if (renderer.Render(info, new RenderTarget(context.Queue), frame.Width, frame.Height, true) is not
                { } color)
                return;

            using var commands = context.Device.CreateCommandEncoder(new CommandEncoderDescriptor
                { Label = "PresentSceneToCanvas" });
            if (color.Tex.GetFormat() == frame.Format)
            {
                commands.CopyTextureToTexture(
                    new TexelCopyTextureInfo { Texture = color.Tex },
                    new TexelCopyTextureInfo { Texture = frame.Texture },
                    new Extent3D(frame.Width, frame.Height, 1));
            }
            else
            {
                var blitShader = shaderManager.GetCurrentShader<IBlitShader>();
                if (_blitPipeline?.IsUpToDate(blitShader, frame.Format) != true)
                {
                    _blitPipeline?.Dispose();
                    _blitPipeline = new BlitPipeline(loader, blitShader, frame.Format);
                }

                _blitPipeline.Apply(commands, color.View, frame.View);
            }

            commands.FinishAndSubmit(context.Queue);
            frame.Present();
        }
    }
}
