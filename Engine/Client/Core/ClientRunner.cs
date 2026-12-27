using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Engine.Common.Core.Assets;
using Engine.Client.Renderer.ClientCommon;
using Engine.Client.Core.Game;
using Engine.Client.Core.LayerSystem;
using Engine.Client.Core.Networking;
using Engine.Client.Renderer;
using Engine.Client.Renderer.Instancing;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Renderers;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core;
using Engine.Common.Core.Config;
using Engine.Common.Core.Games;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Systems;
using WebGpuSharp;

namespace Engine.Client.Core;

public interface IApplication : IHostedLifecycleService;

public class ClientRunner<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TApplication> where TApplication : class, IApplication
{
    protected ClientRunner(IHostApplicationBuilder builder, ClientConfiguration? clientConfiguration)
    {
        var services = builder.Services;
        clientConfiguration ??= new ClientConfiguration();
        services.AddSingleton(clientConfiguration);

        var assetConfiguration = builder.Configuration.GetSection(AssetClientConfiguration.Section)
                                     .Get<AssetClientConfiguration>() ?? new AssetClientConfiguration();

        // Platform and core systems
        services.AddSingleton<AssetResources>(provider =>
            provider.GetService<IAssetSource>() is { } source
                ? new AssetResources(provider.GetRequiredService<ResourceManager>(), source,
                    provider.GetRequiredService<GpuUploadQueue>(), assetConfiguration)
                : null!);
        services.AddSingleton<Scene>(provider => new Scene(
            provider.GetRequiredService<ResourceManager>(),
            provider.GetRequiredService<GpuUploadQueue>(),
            provider.GetService<IAssetSource>(),
            provider.GetService<AssetResources>()));
        services.AddSingleton<IRenderableInstanceCollectionBuilder, UnifiedRenderableInstanceCollectionBuilder>();
        services.AddSingleton<WalkingPlayer>();
        services.AddSingleton<PhysicsDebugView>();
        services.AddSingleton<IDebugLineSource>(provider => provider.GetRequiredService<PhysicsDebugView>());
        services.AddSingleton<PlayerCamera>();
        services.AddSingleton<ICamera>(provider => provider.GetRequiredService<PlayerCamera>());

        // Asset management
        services.AddAssetClient(assetConfiguration);

        // Ecs Game Logic
        services.AddSingleton<ClientGameLogic>();
        services.AddSingleton<NClientEcsWorld>();
        services.AddSingleton(new PlayerSettings());
        services.AddService<PlayerInputSystem>();
        services.AddService<ClientPhysicsSystem>();
        services.AddSingleton<ClientDestruction>();
        services.AddSingleton<IEntityDrawSource, DestructionDrawSource>();

        // UI/Rendering
        services.AddService<LayerStack>();
        services.AddSingleton<Instanced3dDeferredRenderer>();
        services.AddSingleton<ClientConnectionLayer>();


        // Cooked textures are BC-compressed; every desktop GPU supports BC.
        services.AddWebGpu(builder.Configuration, [.. DawnFeatures.ForMultiThreadedDevice, FeatureName.TextureCompressionBC]);
        services.AddService<ResourceManager>();

        services.AddService<PeriodicUpdater>();
        // The editor brings its own, which reloads shaders from their sources.
        if (services.All(service => service.ServiceType != typeof(IShaderManager)))
        {
            services.AddSingleton<CompiledShaderManager>();
            if (assetConfiguration.Address is null)
                services.AddSingleton<IShaderManager>(provider => provider.GetRequiredService<CompiledShaderManager>());
            else
                services.AddService<AssetShaderManager, IShaderManager>();
        }

        // Background services
        services.AddHostedService<TApplication>();
        // Networking
        services.AddService<ClientNetworkManager>();
        services.AddAsRpcSystem<IGatewayClient, ClientNetworkManager>();
        services.AddGatewayProxy();
        services.AddAsRpcSystem<IGatewayClockClient, ClientNetworkManager>();
        services.AddGatewayClockProxy();
        services.AddAsRpcSystem<IWorldStream, ClientNetworkManager>();
        services.AddAsRpcSystem<ILatencyClient, ClientNetworkManager>();
        services.AddAsRpcSystem<INetworkLatencyClient, ClientNetworkManager>();
        services.AddPlayerInputProxy();
        services.AddLatencyProxy();
        services.AddNetworkLatencyProxy();
        services.AddDestructionProxy();

        builder.AddGameModule();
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