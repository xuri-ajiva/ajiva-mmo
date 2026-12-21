using System.Numerics;
using Client.Common;
using Client.Game;
using Client.LayerSystem;
using Client.Networking;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Renderers;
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
    ICamera camera,
    WalkingPlayer? walkingPlayer = null,
    Instanced3dDeferredRenderer? renderer = null)
    : IAjivaLayer, IEventHandler<AjivaMouseEvent>, IEventHandler<AjivaKeyboardEvent>
{
    /// <summary>Vertical offset from the player's eye to the capsule centre (EyeHeight 1.65 - Height/2 0.90).</summary>
    private static readonly Vector3 EyeToCapsuleCenter = new(0, -0.75f, 0);

    private ICamera ActiveCamera => renderer?.ActiveWorld is { IsLive: false } shadow ? shadow.Camera : camera;
    private bool IsLiveWorld => renderer?.ActiveWorld.IsLive ?? true;

    public Vector3 CurrentPosition { get; set; }
    public Quaternion CurrentRotation { get; set; }
    private i32 _lastConnectedServerCount;
    private bool _sentInitialUpdate;

    public void Attach()
    {
    }

    public void Update(UpdateInfo info)
    {
        ActiveCamera.Update(info);
        if (!IsLiveWorld) return;

        var connectedServers = networkManager.ConnectedGameServerCount;
        if (!networkManager.IsConnected || connectedServers == 0)
        {
            _lastConnectedServerCount = 0;
            _sentInitialUpdate = false;
            return;
        }

        // Report the player capsule centre & velocity when walking, or eye-derived capsule centre when flying.
        var view = camera.View;
        var cameraRotation = Quaternion.CreateFromRotationMatrix(view.ViewMatrix);
        Vector3 bodyPosition;
        Vector3 velocity;
        if (walkingPlayer?.State is { } walk)
        {
            bodyPosition = walk.Outline.Transform.Position;
            velocity = walk.Velocity;
        }
        else
        {
            bodyPosition = view.Position + EyeToCapsuleCenter;
            velocity = _sentInitialUpdate && info.DeltaTime > 1e-4f
                ? (bodyPosition - CurrentPosition) / info.DeltaTime
                : Vector3.Zero;
        }

        var serversChanged = connectedServers != _lastConnectedServerCount;
        _lastConnectedServerCount = connectedServers;

        if (!_sentInitialUpdate || serversChanged
            || Vector3.Distance(CurrentPosition, bodyPosition) > 0.01f
            || Quaternion.Dot(CurrentRotation, cameraRotation) < 0.9999f)
        {
            networkManager.SendPlayerUpdate(bodyPosition, cameraRotation, velocity);
            _sentInitialUpdate = true;
        }

        CurrentPosition = bodyPosition;
        CurrentRotation = cameraRotation;
    }

    public void Detach()
    {
    }

    private bool _updateEnabled = true;
    public ref bool Enabled => ref _updateEnabled;

    public void OnEvent(ref AjivaEvent<AjivaMouseEvent> inputEvent)
    {
        if (ActiveCamera is IEventHandler<AjivaMouseEvent> handler)
        {
            handler.OnEvent(ref inputEvent);
        }
    }

    public void OnEvent(ref AjivaEvent<AjivaKeyboardEvent> inputEvent)
    {
        if (ActiveCamera is IEventHandler<AjivaKeyboardEvent> handler)
        {
            handler.OnEvent(ref inputEvent);
        }
    }
}