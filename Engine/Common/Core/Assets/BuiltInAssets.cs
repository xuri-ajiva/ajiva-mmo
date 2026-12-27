namespace Engine.Common.Core.Assets;

/// <summary>
/// Stable asset IDs for built-in meshes and materials that clients always have without needing to cook or fetch from
/// the asset server.
/// </summary>
public static class BuiltInAssets
{
    /// <summary>Unit character capsule (radius 0.3 m, total height 1.8 m, centered at origin).</summary>
    public static readonly AssetId CapsuleMesh = AssetId.FromKey("builtin/mesh/capsule");

    /// <summary>Default player material used with <see cref="CapsuleMesh"/>.</summary>
    public static readonly AssetId PlayerMaterial = AssetId.FromKey("builtin/material/player");
}
