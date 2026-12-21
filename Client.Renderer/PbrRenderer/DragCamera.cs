using System.Numerics;
using Common.Systems;
using Hexa.NET.ImGui;

namespace Client.Renderer.PbrRenderer;

public interface ICamera
{
    f32 AspectRatio { set; }

    /// <summary>The camera as it is now; may be read from any thread.</summary>
    CameraView View { get; }

    /// <summary>Both sides of the camera at one moment.</summary>
    CameraViews Views => new(View);

    /// <summary>Whether the camera is currently attached to the local player in first person (so its own body should be hidden).</summary>
    bool IsFirstPerson => false;

    /// <summary>Whether it listens to the keyboard and mouse, such as while the pointer is over the scene.</summary>
    void SetInputEnabled(bool enabled)
    {
    }

    void Update(UpdateInfo info);
}

public class DragCamera : ICamera
{
    private f32 _yaw;
    private f32 _pitch;
    private Quaternion _camRot = Quaternion.Identity;
    private Vector3 _camTarget = Vector3.Zero;

    public f32 AspectRatio { get; set; } = 1;

    public CameraView View => new(_camTarget, //todo fix maybe
        Matrix4x4.CreateTranslation(-_camTarget) * Matrix4x4.CreateFromQuaternion(Quaternion.Inverse(_camRot)),
        ReversedProjection.CreatePerspectiveFieldOfView((f32)(2 * Math.PI / 5), AspectRatio, 0.01f, 1000f));

    public void Update(UpdateInfo info)
    {
        if (ImGui.IsMouseDragging(ImGuiMouseButton.Left))
        {
            _camTarget += Vector3.Transform(new Vector3(
                -ImGui.GetIO().MouseDelta.X * 0.02f,
                ImGui.GetIO().MouseDelta.Y * 0.02f,
                0), _camRot);
        }

        if (ImGui.IsMouseDragging(ImGuiMouseButton.Right))
        {
            _yaw -= ImGui.GetIO().MouseDelta.X * 0.005f;
            _pitch -= ImGui.GetIO().MouseDelta.Y * 0.005f;
            _camRot =
                Quaternion.CreateFromAxisAngle(Vector3.UnitY, _yaw) *
                Quaternion.CreateFromAxisAngle(Vector3.UnitX, _pitch);
        }

        // allow zoom in
        var scroll = ImGui.GetIO().MouseWheel;
        if (scroll != 0)
        {
            _camTarget += Vector3.Transform(new Vector3(0, 0, scroll * -0.5f), _camRot);
        }
    }
}
