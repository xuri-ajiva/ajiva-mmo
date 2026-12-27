using Engine.Common.Core.Systems;

namespace Engine.Client.Renderer.PbrRenderer;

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
