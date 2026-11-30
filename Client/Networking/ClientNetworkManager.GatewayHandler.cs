using Common;
using Common.Networking.AjivaQuic;
using Common.Rpc;
using Common.SpacialPartitioning;
using Polly;

namespace Client.Networking;

public partial class ClientNetworkManager : IGatewayClient
{
    public void LoadLevel(string levelName, SpacialGridInfo gridInfo)
    {
        logger.LogInformation("Loading level: {LevelName}", levelName);
        GameLogic.LoadLevel(levelName);
        GameLogic.InitializeSpacialGrid(gridInfo);
    }

    public void ServerList(string[] endpoints)
    {
        GameServerEndpoints = endpoints;
        logger.LogInformation("Received server list with {ServerCount} servers", endpoints.Length);
    }

    /// <summary>
    /// The connection to the cluster manager's gateway. Its calls land on <see cref="ClientNetworkManager"/> and are
    /// dispatched from the frame loop.
    /// </summary>
    public class GatewayHandler(
        ILogger<ClientNetworkManager> logger,
        QClient client,
        Instrumentation instrumentation,
        Guid clientId)
    {
        protected internal readonly QClient Client = client;

        public async Task ConnectGateway(string address)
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
                    CancellationToken.None);

            Join();
        }

        /// <summary>Asks the gateway for the level and the game servers; see <see cref="IGateway.Join"/>.</summary>
        public void Join() => Client.GetProxy<IGateway>().Join(null!, clientId);

        public async Task DisconnectGateway()
        {
            if (Client.IsConnected)
            {
                await Client.DisconnectAsync();
            }
        }
    }
}
