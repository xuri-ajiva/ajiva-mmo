using System.Numerics;
using Engine.Client.Core.Game;
using Engine.Client.Renderer.PbrRenderer;
using Xunit;

namespace Tests.Client.Renderer;

public class CameraListenerTests
{
    [Theory]
    [InlineData(-90, 0, 0, 0, -1, 1, 0, 0)]
    [InlineData(0, 0, 1, 0, 0, 0, 0, 1)]
    [InlineData(0, 60, 0.5f, 0.866f, 0, 0, 0, 1)]
    public void EarsAreBesideTheViewDirection(float yaw, float pitch, float x, float y, float z, float rightX, float rightY, float rightZ)
    {
        var camera = new FreeCamera();
        camera.SetPosition(new Vector3(1, 2, 3));
        camera.SetLookDirection(yaw, pitch);
        var view = camera.View;

        var listener = CameraListener.Of(view);

        Assert.Equal(new Vector3(1, 2, 3), listener.Position);
        Assert.True(Vector3.Distance(new Vector3(x, y, z), view.Rays.Forward) < 0.01f, $"looks to {view.Rays.Forward}");
        Assert.True(Vector3.Distance(new Vector3(rightX, rightY, rightZ), listener.Right) < 0.01f, $"right is {listener.Right}");
    }
}
