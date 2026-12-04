using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Client.Assets;
using Client.Common;
using Client.Game;
using Client.LayerSystem;
using Client.Networking;
using Client.Renderer;
using Client.Renderer.Instancing;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Renderers;
using Client.Renderer.Resources;
using Client.WebGpu;
using Client.Wgsl;
using Common;
using Common.Config;
using Common.Networking.Rpc;
using Common.Rpc;
using Common.Ecs;
using Common.Systems;
using WebGpuSharp;

namespace Client;

public interface IApplication : IHostedLifecycleService;

public class ClientRunner<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TApplication> where TApplication : class, IApplication
{
    protected ClientRunner(IHostApplicationBuilder builder, ClientConfiguration? clientConfiguration)
    {
        var services = builder.Services;
        services.AddSingleton(clientConfiguration ?? new ClientConfiguration());

        // Platform and core systems
        services.AddSingleton<ModelHelper>();
        services.AddSingleton<Scene>();
        services.AddSingleton<IRenderableInstanceCollectionBuilder, UnifiedRenderableInstanceCollectionBuilder>();
        services.AddSingleton<ICamera, FreeCamera>();

        // Asset management
        services.AddSingleton<EntityAssetRegistry>();
        services.AddAssetClient(builder.Configuration.GetSection(AssetClientConfiguration.Section)
                                    .Get<AssetClientConfiguration>() ?? new AssetClientConfiguration());

        // Ecs Game Logic
        services.AddSingleton<ClientGameLogic>();
        services.AddSingleton<NClientEcsWorld>();
        services.AddService<PlayerInputSystem>();

        // UI/Rendering
        services.AddService<LayerStack>();
        services.AddSingleton<Instanced3dDeferredRenderer>();
        services.AddSingleton<ClientConnectionLayer>();


        // Cooked textures are BC-compressed; every desktop GPU supports BC.
        services.AddWebGpu(builder.Configuration, [.. DawnFeatures.ForMultiThreadedDevice, FeatureName.TextureCompressionBC]);
        services.AddService<ResourceManager>();

        services.AddService<PeriodicUpdater>();
        services.AddService<ShaderReloadManager, IShaderManager>();

        // Background services
        services.AddHostedService<TApplication>();
        // Networking
        services.AddService<ClientNetworkManager>();
        services.AddAsRpcSystem<IGatewayClient, ClientNetworkManager>();
        services.AddGatewayProxy();
        services.AddAsRpcSystem<IWorldStream, ClientNetworkManager>();
        services.AddAsRpcSystem<ILatencyClient, ClientNetworkManager>();
        services.AddPlayerInputProxy();
        services.AddLatencyProxy();
    }

    public async Task RunAsync(IHost app)
    {
        using var scop = app.Services.CreateScope();
        var services = scop.ServiceProvider;

        var instrumentation = services.GetRequiredService<Instrumentation>();
        using var activity = instrumentation.StartActivity(ActivityKind.Client);

        await RunAsync(app, scop);
    }

    protected virtual Task RunAsync(IHost app, IServiceScope root)
    {
        return app.RunAsync();
    }
}