using System.Numerics;
using Engine.Client.Renderer.ClientCommon;
using Engine.Client.Core.Game;
using Engine.Client.Core.LayerSystem;
using Engine.Client.Core.Networking;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Renderers;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Games;
using Engine.Common.Core.Systems;
using Engine.Interception;

namespace Engine.Client.Core.Game;

/// <summary>
/// Handles player input and sends updates to server
/// Separated from UI layers for clean architecture
/// </summary>
[ExcludeFromInterception]
public class PlayerInputSystem(
    ClientNetworkManager networkManager,
    ICamera camera,
    WalkingPlayer? walkingPlayer = null,
    Instanced3dDeferredRenderer? renderer = null,
    PlayerSettings? settings = null)
    : IAjivaLayer, IEventHandler<AjivaMouseEvent>, IEventHandler<AjivaKeyboardEvent>
{
    /// <summary>Vertical offset from the player's eye to the capsule centre (EyeHeight 1.65 - Height/2 0.90).</summary>
    private static readonly Vector3 EyeToCapsuleCenter = new(0, -0.75f, 0);

    private ICamera ActiveCamera => renderer?.ActiveWorld is { IsLive: false } shadow ? shadow.Camera : camera;
    private bool IsLiveWorld => renderer?.ActiveWorld.IsLive ?? true;

    public Vector3 CurrentPosition { get; set; }
    public Quaternion CurrentRotation { get; set; }
    private i32 _lastConnectedServerCount;
    private readonly PlayerReports _reports = new();

    public void Attach()
    {
    }

    public void Update(UpdateInfo info)
    {
        ActiveCamera.Update(info);
        if (!IsLiveWorld || settings is { MoveThemselves: false }) return;

        var connectedServers = networkManager.ConnectedGameServerCount;
        if (!networkManager.IsConnected || connectedServers == 0)
        {
            _lastConnectedServerCount = 0;
            _reports.Reset();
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
            // Flying/free-cam moves chunks without launching physics boxes.
            velocity = Vector3.Zero;
        }

        if (connectedServers != _lastConnectedServerCount) _reports.Reset();
        _lastConnectedServerCount = connectedServers;

        if (_reports.IsDue(bodyPosition, cameraRotation, velocity, info.DeltaTime))
            networkManager.SendPlayerUpdate(bodyPosition, cameraRotation, velocity);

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