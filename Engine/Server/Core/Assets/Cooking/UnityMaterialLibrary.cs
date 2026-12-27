using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace Engine.Server.Core.Assets.Cooking;

/// <summary>The parts of a Unity HDRP Lit material the cooker uses. Texture paths are absolute; null when unset.</summary>
public sealed record UnityMaterial(
    string Name,
    Vector4 BaseColor,
    string? BaseColorMap,
    string? NormalMap,
    f32 NormalScale,
    string? MaskMap,
    f32 Metallic,
    f32 Smoothness,
    Vector2 MetallicRemap,
    Vector2 SmoothnessRemap,
    Vector2 AORemap,
    string? EmissiveColorMap,
    Vector3 EmissiveColor,
    bool Transparent,
    bool AlphaCutoffEnabled,
    f32 AlphaCutoff,
    bool DoubleSided);

/// <summary>Converts HDRP mask maps to the ORM layout <see cref="Engine.Common.Core.Assets.MaterialData"/> uses.</summary>
public static class HdrpMaskMap
{
    /// <summary>
    /// Rewrites RGBA8 texels in place. HDRP: R metallic, G occlusion, B detail mask, A smoothness. ORM: R occlusion,
    /// G roughness (1 - smoothness), B metallic, A 255. The material's remap ranges are applied.
    /// </summary>
    public static void ToOrm(Span<u8> rgba, UnityMaterial material)
    {
        var (metal, smooth, ao) = (material.MetallicRemap, material.SmoothnessRemap, material.AORemap);
        for (var i = 0; i < rgba.Length; i += 4)
        {
            var (metallic, occlusion, smoothness) = (rgba[i] / 255f, rgba[i + 1] / 255f, rgba[i + 3] / 255f);
            rgba[i] = Unorm8(f32.Lerp(ao.X, ao.Y, occlusion));
            rgba[i + 1] = Unorm8(1 - f32.Lerp(smooth.X, smooth.Y, smoothness));
            rgba[i + 2] = Unorm8(f32.Lerp(metal.X, metal.Y, metallic));
            rgba[i + 3] = 255;
        }
    }

    private static u8 Unorm8(f32 value) => (u8)MathF.Round(Math.Clamp(value, 0, 1) * 255);
}

/// <summary>
/// Reads the <c>.mat</c> files of a Unity project folder. Unity materials refer to textures by GUID, which the
/// <c>.meta</c> file next to every asset maps to its path. Only the simple YAML subset Unity writes for materials is
/// parsed: <c>m_TexEnvs</c>, <c>m_Floats</c> and <c>m_Colors</c> entries.
/// </summary>
public sealed partial class UnityMaterialLibrary
{
    private readonly Dictionary<string, string> _assetsByGuid = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _materialsByName = new(StringComparer.OrdinalIgnoreCase);

    public UnityMaterialLibrary(string root)
    {
        foreach (var meta in Directory.EnumerateFiles(root, "*.meta", SearchOption.AllDirectories))
        {
            var asset = meta[..^".meta".Length];
            foreach (var line in File.ReadLines(meta).Take(4))
            {
                if (!line.StartsWith("guid: ", StringComparison.Ordinal)) continue;
                _assetsByGuid[line["guid: ".Length..].Trim()] = asset;
                break;
            }

            if (asset.EndsWith(".mat", StringComparison.OrdinalIgnoreCase) && File.Exists(asset))
                _materialsByName[Path.GetFileNameWithoutExtension(asset)] = asset;
        }
    }

    public i32 Count => _materialsByName.Count;

    public UnityMaterial? Find(string name) =>
        _materialsByName.TryGetValue(name, out var path) ? Parse(name, path) : null;

    private UnityMaterial Parse(string name, string path)
    {
        Dictionary<string, string> textures = [];
        Dictionary<string, f32> floats = [];
        Dictionary<string, Vector4> colors = [];

        string? pendingTexture = null;
        foreach (var line in File.ReadLines(path))
        {
            if (TexEnvName().Match(line) is { Success: true } texEnv)
            {
                pendingTexture = texEnv.Groups[1].Value;
                continue;
            }

            if (pendingTexture is not null && TextureGuid().Match(line) is { Success: true } guid)
            {
                if (_assetsByGuid.TryGetValue(guid.Groups[1].Value, out var texture)) textures[pendingTexture] = texture;
                pendingTexture = null;
            }
            else if (FloatEntry().Match(line) is { Success: true } number)
            {
                floats[number.Groups[1].Value] = f32.Parse(number.Groups[2].Value, CultureInfo.InvariantCulture);
            }
            else if (ColorEntry().Match(line) is { Success: true } color)
            {
                colors[color.Groups[1].Value] = new Vector4(Float(color, 2), Float(color, 3), Float(color, 4), Float(color, 5));
            }
        }

        return new UnityMaterial(
            name,
            colors.GetValueOrDefault("_BaseColor", Vector4.One),
            textures.GetValueOrDefault("_BaseColorMap"),
            textures.GetValueOrDefault("_NormalMap"),
            floats.GetValueOrDefault("_NormalScale", 1),
            textures.GetValueOrDefault("_MaskMap"),
            floats.GetValueOrDefault("_Metallic", 0),
            floats.GetValueOrDefault("_Smoothness", 0.5f),
            new Vector2(floats.GetValueOrDefault("_MetallicRemapMin", 0), floats.GetValueOrDefault("_MetallicRemapMax", 1)),
            new Vector2(floats.GetValueOrDefault("_SmoothnessRemapMin", 0), floats.GetValueOrDefault("_SmoothnessRemapMax", 1)),
            new Vector2(floats.GetValueOrDefault("_AORemapMin", 0), floats.GetValueOrDefault("_AORemapMax", 1)),
            textures.GetValueOrDefault("_EmissiveColorMap"),
            colors.TryGetValue("_EmissiveColor", out var emissive) ? new Vector3(emissive.X, emissive.Y, emissive.Z) : Vector3.Zero,
            floats.GetValueOrDefault("_SurfaceType", 0) > 0,
            floats.GetValueOrDefault("_AlphaCutoffEnable", 0) > 0,
            floats.GetValueOrDefault("_AlphaCutoff", 0.5f),
            floats.GetValueOrDefault("_DoubleSidedEnable", 0) > 0);

        static f32 Float(Match match, i32 group) => f32.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);
    }

    // "    - _BaseColorMap:" (a texture entry; its m_Texture line follows)
    [GeneratedRegex(@"^\s*- (_\w+):\s*$")]
    private static partial Regex TexEnvName();

    // "        m_Texture: {fileID: 2800000, guid: 3714ce..., type: 3}"
    [GeneratedRegex(@"^\s*m_Texture: \{fileID: [1-9]\d*, guid: ([0-9a-f]{32})")]
    private static partial Regex TextureGuid();

    // "    - _Metallic: 1"
    [GeneratedRegex(@"^\s*- (_\w+): (-?[\d.]+(?:[eE][-+]?\d+)?)\s*$")]
    private static partial Regex FloatEntry();

    // "    - _BaseColor: {r: 1, g: 1, b: 1, a: 1}"
    [GeneratedRegex(@"^\s*- (_\w+): \{r: (-?[\d.eE+-]+), g: (-?[\d.eE+-]+), b: (-?[\d.eE+-]+), a: (-?[\d.eE+-]+)\}")]
    private static partial Regex ColorEntry();
}
