using System.Numerics;
using MemoryPack;

namespace Common.Assets;

/// <summary>glTF <c>alphaMode</c>.</summary>
public enum AlphaMode : u8
{
    Opaque,

    /// <summary>Texels with alpha below <see cref="MaterialData.AlphaCutoff"/> are discarded.</summary>
    Mask,

    /// <summary>Alpha-blended; drawn in the transparent pass.</summary>
    Blend,
}

/// <summary>A surface that the GPU calculates from where it is in the world.</summary>
public enum SurfacePattern : u8
{
    None,

    /// <summary>The Mandelbrot set, with the point i at the world's origin.</summary>
    Mandelbrot,

    /// <summary>A road surface of tar and crushed stone. Like all that follow life-size at a scale of 1, it can be wet.</summary>
    Asphalt,

    /// <summary>Loose crushed stone.</summary>
    Gravel,

    /// <summary>Fallen leaves on soil.</summary>
    Litter,

    /// <summary>Short, partly withered grass.</summary>
    Meadow,

    /// <summary>The bark of upright trunks.</summary>
    Bark,
}

/// <summary>A texture slot: the texture asset and the UV set it is sampled with (glTF <c>texCoord</c>).</summary>
[MemoryPackable]
public readonly partial record struct TextureRef(AssetId Texture, u8 TexCoord = 0)
{
    public bool IsEmpty => Texture.IsEmpty;

    public static implicit operator TextureRef(AssetId texture) => new(texture);
}

/// <summary>
/// The render blob of a material asset, with the meaning and defaults of glTF 2.0's metallic-roughness material
/// (plus <c>KHR_materials_emissive_strength</c>). Start from <see cref="Default"/> and set what differs with
/// <c>with</c>. Empty slots are unused.
/// <para>
/// Slots may share a texture, most often <see cref="MetallicRoughnessTexture"/> and <see cref="OcclusionTexture"/>
/// (one ORM image: R occlusion, G roughness, B metallic). Consumers load and bind per <see cref="AssetId"/>, so a
/// shared texture exists once; <see cref="Textures"/> lists each one once.
/// </para>
/// </summary>
[MemoryPackable]
public sealed partial record MaterialData
{
    public static MaterialData Default { get; } = new();

    /// <summary>Linear RGBA, multiplied with the base colour texture (sRGB).</summary>
    public Vector4 BaseColorFactor { get; init; } = Vector4.One;

    public TextureRef BaseColorTexture { get; init; }

    public f32 MetallicFactor { get; init; } = 1;
    public f32 RoughnessFactor { get; init; } = 1;

    /// <summary>G roughness, B metallic, multiplied with the factors.</summary>
    public TextureRef MetallicRoughnessTexture { get; init; }

    /// <summary>Tangent-space normals, stored as BC5 (X, Y); the shader rebuilds Z.</summary>
    public TextureRef NormalTexture { get; init; }

    public f32 NormalScale { get; init; } = 1;

    /// <summary>R ambient occlusion.</summary>
    public TextureRef OcclusionTexture { get; init; }

    public f32 OcclusionStrength { get; init; } = 1;

    public TextureRef EmissiveTexture { get; init; }

    /// <summary>Linear RGB in 0..1; <see cref="EmissiveStrength"/> scales it for HDR emission.</summary>
    public Vector3 EmissiveFactor { get; init; } = Vector3.Zero;

    public f32 EmissiveStrength { get; init; } = 1;

    public AlphaMode AlphaMode { get; init; } = AlphaMode.Opaque;
    public f32 AlphaCutoff { get; init; } = 0.5f;
    public bool DoubleSided { get; init; }

    /// <summary>Multiplied with the base color; natural ones also with the roughness, and they bend the normal.</summary>
    public SurfacePattern Pattern { get; init; }

    /// <summary>Units of the pattern per metre.</summary>
    public f32 PatternScale { get; init; } = 1;

    /// <summary>From 0 for dry to 1; for patterns that can be wet.</summary>
    public f32 Wetness { get; init; }

    /// <summary>The share of light that is sent back to where it comes from, as road signs do, from 0 to 1. Multiplied with the base color.</summary>
    public f32 Retroreflection { get; init; }

    /// <summary>Linear RGB of the light that fuzz on cloth scatters, most at grazing angles (<c>KHR_materials_sheen</c>).</summary>
    public Vector3 Sheen { get; init; }

    /// <summary>Low for velvet, which only glows at its edges; high for wool.</summary>
    public f32 SheenRoughness { get; init; } = 0.5f;

    /// <summary>How much of a clear varnish is on the surface, from 0 to 1 (<c>KHR_materials_clearcoat</c>). Normal maps don't bend it.</summary>
    public f32 Clearcoat { get; init; }

    public f32 ClearcoatRoughness { get; init; } = 0.08f;

    /// <summary>How strongly a thin film colors what is mirrored, from 0 to 1, as on soap bubbles and holographic foil (<c>KHR_materials_iridescence</c>).</summary>
    public f32 Iridescence { get; init; }

    /// <summary>Of the film, in nanometres. The thicker, the more colors follow each other as the surface turns.</summary>
    public f32 FilmThickness { get; init; } = 400;

    /// <summary>How much thicker and thinner than <see cref="FilmThickness"/> the film is in places, in nanometres.</summary>
    public f32 FilmVariation { get; init; }

    /// <summary>1 for hair that runs along the V direction of the texture: highlights lie across the strands.</summary>
    public f32 Strands { get; init; }

    /// <summary>How far light gets around in the surface before it leaves, for red, green and blue, from 0 to 1. For skin red is the most.</summary>
    public Vector3 Subsurface { get; init; }

    /// <summary>
    /// For sheer fabric, how much of <see cref="UnderColor"/> its yarn covers, seen straight on and at rest; 0 for everything
    /// else. Stretched by its skeleton it covers less, and seen at an angle more.
    /// </summary>
    public f32 Knit { get; init; }

    /// <summary>Linear RGB of what is under sheer fabric.</summary>
    public Vector3 UnderColor { get; init; }

    [MemoryPackIgnore]
    public bool HasLayers => Sheen != Vector3.Zero || Clearcoat > 0 || Iridescence > 0 || Strands > 0 || Subsurface != Vector3.Zero || Knit > 0;

    /// <summary>Every texture this material uses, each once.</summary>
    [MemoryPackIgnore]
    public IEnumerable<AssetId> Textures =>
        new[] { BaseColorTexture, MetallicRoughnessTexture, NormalTexture, OcclusionTexture, EmissiveTexture }
            .Where(slot => !slot.IsEmpty).Select(slot => slot.Texture).Distinct();
}
