namespace Engine.Client.Renderer;

/// <summary>What the camera sees on surfaces, see <see cref="Engine.Client.Renderer.Wgsl.SurfaceDebug"/>.</summary>
public enum SurfaceView : u32
{
    Shaded,

    /// <summary>Colored by level of detail, from red for the original over green to violet for the coarsest.</summary>
    Levels,
    Meshlets,
    Triangles,

    /// <summary>
    /// Colored by what is loaded: green has all that shows, yellow to red lacks one or more steps of its mesh or a texture,
    /// blue has more than would show, and grey can't have more or less.
    /// </summary>
    Loaded,
}
