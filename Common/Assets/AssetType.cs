namespace Common.Assets;

/// <summary>What an asset is, which decides how its blobs are read.</summary>
public enum AssetType : u16
{
    None = 0,
    Texture = 1,
    Mesh = 2,
    Material = 3,
    Prefab = 4,
    Level = 5,
    Shader = 6,

    /// <summary>Not rendered yet. Further asset types (audio, scripts, ...) are added here.</summary>
    SkeletalAnimation = 7,

    /// <summary>No blobs; depends on every published shader, so a client loads them all with one closure.</summary>
    ShaderSet = 8,
}

/// <summary>
/// Which consumers need a blob or a dependency. A worker resolves a closure with <c>Collision | Logic</c> and skips
/// textures; a client uses <see cref="Render"/> (and more as it needs).
/// </summary>
[Flags]
public enum AssetChannels : u32
{
    None = 0,
    Render = 1 << 0,
    Collision = 1 << 1,
    Logic = 1 << 2,
    Audio = 1 << 3,
    All = Render | Collision | Logic | Audio,
}
