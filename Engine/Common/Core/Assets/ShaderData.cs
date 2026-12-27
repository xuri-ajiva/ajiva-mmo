using MemoryPack;

namespace Engine.Common.Core.Assets;

/// <summary>
/// The render blob of a shader asset: WGSL for the shader class <paramref name="Name"/>, generated from C# whose
/// layout code has <paramref name="InterfaceHash"/>. A client swaps the text into its own build of that shader only if
/// its hash is the same; there is no source map, which stays with the editor.
/// </summary>
[MemoryPackable]
public sealed partial record ShaderData(string Name, u64 InterfaceHash, string Wgsl);

/// <summary>Where shaders are in the catalog.</summary>
public static class ShaderAssets
{
    public const string SetKey = "shaders";

    /// <summary>The <see cref="AssetType.ShaderSet"/> every published shader is a dependency of.</summary>
    public static AssetId Set { get; } = AssetId.FromKey(SetKey);

    /// <summary>The key of the shader class <paramref name="name"/>, for example <c>shaders/GizmoShader</c>.</summary>
    public static string Key(string name) => $"{SetKey}/{name}";
}
