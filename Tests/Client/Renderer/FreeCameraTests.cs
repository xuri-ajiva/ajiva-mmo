using System.Numerics;
using Engine.Client.Renderer.ClientCommon;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Common.Core.Systems;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class FreeCameraTests
{
    [Fact]
    public void Keyboard_W_moves_camera_forward_and_right_drag_rotates_view()
    {
        var camera = new FreeCamera();
        camera.SetPosition(new Vector3(16, 10, 16));
        camera.SetLookDirection(-135, -30);

        var initialPos = camera.View.Position;
        var initialView = camera.View.ViewMatrix;

        var keyDown = new AjivaKeyboardEvent(AjivaKey.W, AjivaKeyModifiers.None, AjivaKeyboardEventType.KeyDown);
        var keyEv = new AjivaEvent<AjivaKeyboardEvent>(ref keyDown, false);
        camera.OnEvent(ref keyEv);
        camera.Update(new UpdateInfo(1, 0.5f, 0.5f));

        Assert.NotEqual(initialPos, camera.View.Position);

        var movedView = camera.View.ViewMatrix;
        var down = new AjivaMouseEvent(AjivaMouseEventType.ButtonDown, AjivaMouseButton.Right, 500, 500, 0, 0);
        var downEv = new AjivaEvent<AjivaMouseEvent>(ref down, false);
        camera.OnEvent(ref downEv);

        var move = new AjivaMouseEvent(AjivaMouseEventType.Move, AjivaMouseButton.Left, 600, 480, 100, -20);
        var moveEv = new AjivaEvent<AjivaMouseEvent>(ref move, false);
        camera.OnEvent(ref moveEv);

        // At once, so that the frame that took the input already shows it.
        Assert.NotEqual(movedView, camera.View.ViewMatrix);
    }

    [Fact]
    public void The_wheel_changes_the_speed_only_while_the_right_button_is_held()
    {
        var camera = new FreeCamera();
        var before = camera.MovementSpeed;
        Send(AjivaMouseEventType.Scroll, 1);
        Assert.Equal(before, camera.MovementSpeed);

        Send(AjivaMouseEventType.ButtonDown);
        Send(AjivaMouseEventType.Scroll, 1);
        Assert.True(camera.MovementSpeed > before);
        for (var i = 0; i < 100; i++) Send(AjivaMouseEventType.Scroll, -1);
        Assert.Equal(FreeCamera.MinMovementSpeed, camera.MovementSpeed);
        for (var i = 0; i < 100; i++) Send(AjivaMouseEventType.Scroll, 100);
        Assert.Equal(FreeCamera.MaxMovementSpeed, camera.MovementSpeed);

        void Send(AjivaMouseEventType type, float deltaY = 0)
        {
            var data = new AjivaMouseEvent(type, AjivaMouseButton.Right, 0, 0, 0, deltaY);
            var sent = new AjivaEvent<AjivaMouseEvent>(ref data, false);
            camera.OnEvent(ref sent);
        }
    }
}
