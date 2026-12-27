using Engine.Common.Core;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.SpacialPartitioning;
using Polly;

namespace Engine.Client.Core.Networking;

public partial class ClientNetworkManager : IGatewayClient
{
    public void LoadLevel(string levelName, SpacialGridInfo gridInfo, u64 worldSeed)
    {
        logger.LogInformation("Loading level: {LevelName} (world seed {WorldSeed})", levelName, worldSeed);
        GameLogic.LoadLevel(levelName, worldSeed);
        GameLogic.InitializeSpacialGrid(gridInfo);
    }

    public void ServerList(string[] endpoints)
    {
        GameServerEndpoints = endpoints;
        logger.LogInformation("Received server list with {ServerCount} servers", endpoints.Length);
        ServerListChanged?.Invoke(endpoints);
        if (!clientConfiguration.AutoConnect) return;
        foreach (var endpoint in endpoints) ConnectInBackground(endpoint);
    }

    /// <summary>
    /// The connection to the cluster manager's gateway. Its calls land on <see cref="ClientNetworkManager"/> and are
    /// dispatched from the frame loop.
    /// </summary>
    public class GatewayHandler(
        ILogger<ClientNetworkManager> logger,
        LinkClient client,
        Instrumentation instrumentation,
        Guid clientId)
    {
        protected internal readonly LinkClient Client = client;

        public ConnectionState State => Client.State;
        public bool IsConnected => Client.IsConnected;
        public LinkDisconnectInfo? LastDisconnect => Client.LastDisconnect;

        public event Action<LinkPeer, LinkDisconnectInfo>? Disconnected
        {
            add => Client.Disconnected += value;
            remove => Client.Disconnected -= value;
        }

        public async Task ConnectGateway(string address, CancellationToken cancellationToken = default)
        {
            if (Client.IsConnected)
            {
                logger.LogWarning(
                    "Gateway client is already connected to a server at {RemoteEndPoint}, Disconnecting...",
                    Client.RemoteEndPoint);
                await Client.DisconnectAsync();
            }

            await Policy.Handle<Exception>()
                .WaitAndRetryAsync(10, _ => TimeSpan.FromSeconds(5))
                .ExecuteAsync(async ct => await Client.ConnectAsync(instrumentation, address, ct),
                    cancellationToken);

            Join();
        }

        /// <summary>Connects once (without Polly retry loop) and sends <see cref="Join"/>.</summary>
        public async Task ConnectOnceAsync(string address, CancellationToken cancellationToken = default)
        {
            if (Client.IsConnected)
                await Client.DisconnectAsync();

            await Client.ConnectAsync(instrumentation, address, cancellationToken);
            if (Client.IsConnected)
                Join();
        }

        /// <summary>Asks the gateway for the level and the game servers; see <see cref="IGateway.Join"/>.</summary>
        public void Join() => Client.GetProxy<IGateway>().Join(clientId);

        public async Task DisconnectGateway()
        {
            if (Client.IsConnected)
            {
                await Client.DisconnectAsync();
            }
        }
    }
}
