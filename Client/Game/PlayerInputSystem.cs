using System.Numerics;
using Client.Common;
using Client.Game;
using Client.LayerSystem;
using Client.Networking;
using Client.Renderer.PbrRenderer;
using Common.Ecs;
using Common.Systems;
using Interception;

namespace Client.Game;

/// <summary>
/// Handles player input and sends updates to server
/// Separated from UI layers for clean architecture
/// </summary>
[ExcludeFromInterception]
public class PlayerInputSystem(
    ClientNetworkManager networkManager,
    ICamera camera)
    : IAjivaLayer, IEventHandler<AjivaMouseEvent>, IEventHandler<AjivaKeyboardEvent>
{
    public Vector3 CurrentPosition { get; set; }
    public Quaternion CurrentRotation { get; set; }
    private i32 _lastConnectedServerCount;
    private bool _sentInitialUpdate;

    public void Attach()
    {
    }

    public void Update(UpdateInfo info)
    {
        camera.Update(info);

        var connectedServers = networkManager.ConnectedGameServerCount;
        if (!networkManager.IsConnected || connectedServers == 0)
        {
            _lastConnectedServerCount = 0;
            _sentInitialUpdate = false;
            return;
        }

        // Get camera transform
        var view = camera.View;
        var cameraPosition = view.Position;
        var cameraRotation = Quaternion.CreateFromRotationMatrix(view.ViewMatrix);
        var serversChanged = connectedServers != _lastConnectedServerCount;
        _lastConnectedServerCount = connectedServers;

        if (!_sentInitialUpdate || serversChanged
            || Vector3.Distance(CurrentPosition, cameraPosition) > 0.01f
            || Quaternion.Dot(CurrentRotation, cameraRotation) < 0.9999f)
        {
            // Send to server
            networkManager.SendPlayerUpdate(cameraPosition, cameraRotation);
            _sentInitialUpdate = true;
        }

        CurrentPosition = cameraPosition;
        CurrentRotation = cameraRotation;
    }

    public void Detach()
    {
    }

    private bool _updateEnabled = true;
    public ref bool Enabled => ref _updateEnabled;

    public void OnEvent(ref AjivaEvent<AjivaMouseEvent> inputEvent)
    {
        if (camera is IEventHandler<AjivaMouseEvent> handler)
        {
            handler.OnEvent(ref inputEvent);
        }
    }

    public void OnEvent(ref AjivaEvent<AjivaKeyboardEvent> inputEvent)
    {
        if (camera is IEventHandler<AjivaKeyboardEvent> handler)
        {
            handler.OnEvent(ref inputEvent);
        }
    }
}