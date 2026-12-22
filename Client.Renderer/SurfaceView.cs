namespace Client.Renderer;

/// <summary>What the camera sees on surfaces, see <see cref="Client.Wgsl.SurfaceDebug"/>.</summary>
public enum SurfaceView : u32
{
    Shaded,

    /// <summary>Colored by level of detail, from red for the original over green to violet for the coarsest.</summary>
    Levels,
    Meshlets,
    Triangles,
}
