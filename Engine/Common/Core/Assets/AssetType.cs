namespace Engine.Common.Core.Assets;

/// <summary>What an asset is, which decides how its blobs are read.</summary>
/// <remarks>
/// When adding a type, decide whether the editor should be able to inspect it. The asset browser
/// (<c>AssetBrowserWidgets</c> in <c>Engine.Editor</c>) lists every type and shows its dependencies, but decodes blobs
/// (<c>LoadDetailAsync</c>) and offers actions (<c>RenderActions</c>) per type. A type without a case there shows
/// "no decoder for this asset type", and the compiler doesn't point it out.
/// </remarks>
public enum AssetType : u16
{
    None = 0,
    Texture = 1,
    Mesh = 2,
    Material = 3,
    Prefab = 4,
    Level = 5,
    Shader = 6,

    /// <summary>Keyframed bone animation clip (<see cref="AnimationClipData"/>).</summary>
    SkeletalAnimation = 7,

    /// <summary>No blobs; depends on every published shader, so a client loads them all with one closure.</summary>
    ShaderSet = 8,

    /// <summary>A short sound (<see cref="SoundBlobHeader"/>), only on the <see cref="AssetChannels.Audio"/> channel.</summary>
    Sound = 9,

    /// <summary>
    /// A level that is made of a seed wherever it is loaded (<see cref="Generation.GeneratorData"/>, for all channels).
    /// Depends on everything it may use.
    /// </summary>
    Generator = 10,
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
