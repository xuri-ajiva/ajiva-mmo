using Engine.Client.Core.Networking;
using Engine.Common.Core.Systems;
using Hexa.NET.ImGui;
using Engine.Interception;

namespace Engine.Client.Core.LayerSystem;

/// <summary>
/// UI layer for connection status and entity debugging
/// Now purely focused on UI - no network logic
/// </summary>
[ExcludeFromInterception]
public class ClientConnectionLayer(ClientNetworkManager networkManager) : IUiRenderLayer
{
    public void Attach()
    {
    }

    public void Update(UpdateInfo info)
    {
    }

    public void Detach()
    {
    }

    public ref bool Enabled => ref _enabled;

    private string _address = "127.0.0.1:7777";
    private bool _enabled = true;

    [ExcludeFromInterception]
    public void RenderUi(UpdateInfo info)
    {
        if (ImGui.Begin("Client Connection"))
        {
            // Connection status and controls
            ImGui.Text($"Round trip: {networkManager.LastNetworkRtt.TotalMilliseconds:F1} ms network, " +
                       $"{networkManager.LastRtt.TotalMilliseconds:F1} ms through the tick, RemoteEndPoint: {networkManager.RemoteEndPoint}");
            ImGui.InputText("Address Gateway", ref _address, 100);
            if (ImGui.Button("Connect Gateway"))
            {
                _ = Task.Run(() => networkManager.Gateway.ConnectGateway(_address));
            }

            if (ImGui.Button("Disconnect Gateway"))
            {
                _ = Task.Run(networkManager.Gateway.DisconnectGateway);
            }

            ImGui.TextWrapped($"Gateway Server: {networkManager.Gateway.Client}");
            ImGui.Text($"Global tick: {networkManager.GlobalTick?.ToString() ?? "not synced"}");
            ImGui.Separator();
            ImGui.InputText("Address Game", ref _address, 100);
            if (networkManager.Gateway.Client.IsNotConnected && ImGui.Button("Connect Game"))
            {
                _ = Task.Run(() => networkManager.ConnectGame(_address));
            }

            if (networkManager.GameServerEndpoints.Length == 0)
            {
                ImGui.Text("Waiting for available game servers from gateway...");
            }
            else
            {
                ImGui.Text("Available Game Servers: ");
                ImGui.SameLine();
                ImGui.Text(networkManager.GameServerEndpoints.Length.ToString());
                if (ImGui.Button("Connect To All"))
                {
                    _ = Task.Run(() => networkManager.ConnectToAllGameServers());
                }

                foreach (var serverEndpoint in networkManager.GameServerEndpoints)
                {
                    if (ImGui.Button($"Connect to {serverEndpoint}"))
                    {
                        _ = Task.Run(() => networkManager.ConnectGame(serverEndpoint));
                    }
                }
            }

            if (networkManager.IsConnected && ImGui.Button("Disconnect Game"))
            {
                _ = Task.Run(networkManager.DisconnectGame);
            }

            ImGui.TextWrapped($"Game Server: {networkManager.RemoteEndPoint}");
        }

        ImGui.End();
    }
}