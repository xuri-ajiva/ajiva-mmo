using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Engine.Common.Core.Assets;
using MemoryPack;

namespace Engine.Server.Core.Assets.Cooking;

/// <summary>
/// Cooks a material source (<c>*.material.json</c>) into an <see cref="AssetType.Material"/> asset. It starts from
/// another material and names only what differs:
/// <code>
/// {
///   "base": "../Props/cube.obj#material/Crate",
///   "baseColor": [0.4, 0.4, 0.45, 1], "roughness": 0.15,
///   "normalTexture": "wet_normal.png"
/// }
/// </code>
/// The base is a material of a model or another material file; without one it is a plain grey-white dielectric. Files
/// are relative to the source. An empty texture takes out the base's. Members are those of <see cref="MaterialData"/>;
/// next to each texture, such as <c>"emissiveTexCoord": 1</c>, goes the UV set of the mesh that it is laid out for.
/// </summary>
public sealed class MaterialCooker(CookSession session, SourceFiles files, ModelSources models)
{
    public const string Suffix = ".material.json";

    /// <summary>What a material without a base starts from; the same as models without PBR data get.</summary>
    public static MaterialData Plain { get; } = MaterialData.Default with { MetallicFactor = 0, RoughnessFactor = 0.5f };

    private static readonly JsonSerializerOptions SourceOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter<AlphaMode>(), new JsonStringEnumConverter<SurfacePattern>() },
    };

    private readonly Dictionary<string, (AssetId Id, MaterialData Data)> _cooked = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _prefix = Path.GetFileName(files.Root).ToLowerInvariant();

    private sealed record Source(
        string? Base = null,
        f32[]? BaseColor = null,
        string? BaseColorTexture = null,
        i32? BaseColorTexCoord = null,
        f32? Metallic = null,
        f32? Roughness = null,
        string? MetallicRoughnessTexture = null,
        i32? MetallicRoughnessTexCoord = null,
        string? NormalTexture = null,
        i32? NormalTexCoord = null,
        f32? NormalScale = null,
        string? OcclusionTexture = null,
        i32? OcclusionTexCoord = null,
        f32? OcclusionStrength = null,
        string? EmissiveTexture = null,
        i32? EmissiveTexCoord = null,
        f32[]? Emissive = null,
        f32? EmissiveStrength = null,
        AlphaMode? AlphaMode = null,
        f32? AlphaCutoff = null,
        bool? DoubleSided = null,
        SurfacePattern? Pattern = null,
        f32? PatternScale = null,
        f32? Wetness = null,
        f32? Retroreflection = null,
        f32[]? Sheen = null,
        f32? SheenRoughness = null,
        f32? Clearcoat = null,
        f32? ClearcoatRoughness = null,
        f32? Iridescence = null,
        f32? FilmThickness = null,
        f32? FilmVariation = null,
        f32? Strands = null,
        f32[]? Subsurface = null,
        f32? Knit = null,
        f32[]? UnderColor = null);

    public static bool IsMaterial(string path) => path.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Cooks the file once per session.</summary>
    /// <exception cref="InvalidDataException">It is malformed, or refers to something that doesn't exist.</exception>
    public AssetId Cook(string path)
    {
        var full = Path.GetFullPath(path);
        var id = IdOf(_prefix, files.Relative(full));
        return session.Keeps(id) ? id : CookFile(full).Id;
    }

    private (AssetId Id, MaterialData Data) CookFile(string path)
    {
        if (_cooked.TryGetValue(path, out var cooked)) return cooked;
        if (!File.Exists(path)) throw new InvalidDataException($"Material {path} does not exist.");
        var relative = files.Relative(path);
        if (relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new InvalidDataException($"Material {path} is outside the source folder {files.Root}.");
        if (!_active.Add(path)) throw new InvalidDataException($"Material {relative} is its own base.");
        try
        {
            var directory = Path.GetDirectoryName(path)!;
            var source = Parse(File.ReadAllText(path), relative);
            var data = Apply(source, BaseOf(source.Base, directory), (texture, kind) => models.CookTexture(texture, directory, kind), relative);
            var id = IdOf(_prefix, relative);
            if (!session.Keeps(id))
                session.Add(new AssetEntry(id, AssetType.Material, Path.GetFileName(path)[..^Suffix.Length],
                    [session.WriteBlob(AssetChannels.Render, 0, MemoryPackSerializer.Serialize(data))],
                    [.. data.Textures.Select(texture => new AssetDependency(texture, AssetChannels.Render))]));
            return _cooked[path] = (id, data);
        }
        finally
        {
            _active.Remove(path);
        }
    }

    private MaterialData BaseOf(string? reference, string directory)
    {
        if (string.IsNullOrEmpty(reference)) return Plain;
        if (IsMaterial(reference)) return CookFile(Path.GetFullPath(models.Find(reference, directory))).Data;
        var hash = reference.IndexOf('#');
        if (hash < 0 || !ModelSources.IsModel(reference[..hash]))
            throw new InvalidDataException($"The base '{reference}' is neither a model's material (model.obj#material/Name) nor a material file.");
        var id = models.ResolveRelative(reference[..hash], directory, reference[(hash + 1)..]);
        var entry = session.Entries.FirstOrDefault(entry => entry.Id == id)
                    ?? throw new InvalidDataException($"The base '{reference}' isn't cooked along with this; cook the material by itself first.");
        if (entry.Type != AssetType.Material) throw new InvalidDataException($"The base '{reference}' is a {entry.Type}.");
        return MemoryPackSerializer.Deserialize<MaterialData>(BlobContent.Read(session.Store, entry.Blobs[0]))!;
    }

    /// <summary>What a source makes of its base, so an editor can preview it with what a cook would.</summary>
    /// <param name="base">The cooked base, or <see cref="Plain"/>.</param>
    /// <param name="texture">The asset of a texture file, by the slot's kind.</param>
    /// <exception cref="InvalidDataException">The source would not cook.</exception>
    public static MaterialData Apply(JsonObject source, MaterialData @base, Func<string, TextureKind, AssetId> texture) =>
        Apply(Parse(source.ToJsonString(), "The material"), @base, texture, "The material");

    internal static AssetId IdOf(string prefix, string relative) =>
        AssetId.FromKey($"{prefix}/{relative[..^Suffix.Length].ToLowerInvariant()}/material");

    private static Source Parse(string json, string context)
    {
        try
        {
            return JsonSerializer.Deserialize<Source>(json, SourceOptions) ?? throw new InvalidDataException($"{context} is empty.");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{context}: {e.Message}", e);
        }
    }

    private static MaterialData Apply(Source source, MaterialData @base, Func<string, TextureKind, AssetId> texture, string context) =>
        @base with
        {
            BaseColorFactor = source.BaseColor switch
            {
                null => @base.BaseColorFactor,
                [var r, var g, var b] => new Vector4(r, g, b, 1),
                [var r, var g, var b, var a] => new Vector4(r, g, b, a),
                _ => throw new InvalidDataException($"{context}: baseColor needs 3 or 4 numbers."),
            },
            BaseColorTexture = Slot(source.BaseColorTexture, source.BaseColorTexCoord, @base.BaseColorTexture, TextureKind.Color, texture),
            MetallicFactor = source.Metallic ?? @base.MetallicFactor,
            RoughnessFactor = source.Roughness ?? @base.RoughnessFactor,
            MetallicRoughnessTexture = Slot(source.MetallicRoughnessTexture, source.MetallicRoughnessTexCoord, @base.MetallicRoughnessTexture, TextureKind.Data, texture),
            NormalTexture = Slot(source.NormalTexture, source.NormalTexCoord, @base.NormalTexture, TextureKind.Normal, texture),
            NormalScale = source.NormalScale ?? @base.NormalScale,
            OcclusionTexture = Slot(source.OcclusionTexture, source.OcclusionTexCoord, @base.OcclusionTexture, TextureKind.Data, texture),
            OcclusionStrength = source.OcclusionStrength ?? @base.OcclusionStrength,
            EmissiveTexture = Slot(source.EmissiveTexture, source.EmissiveTexCoord, @base.EmissiveTexture, TextureKind.Color, texture),
            EmissiveFactor = source.Emissive switch
            {
                null => @base.EmissiveFactor,
                [var r, var g, var b] => new Vector3(r, g, b),
                _ => throw new InvalidDataException($"{context}: emissive needs 3 numbers."),
            },
            EmissiveStrength = source.EmissiveStrength ?? @base.EmissiveStrength,
            AlphaMode = source.AlphaMode ?? @base.AlphaMode,
            AlphaCutoff = source.AlphaCutoff ?? @base.AlphaCutoff,
            DoubleSided = source.DoubleSided ?? @base.DoubleSided,
            Pattern = source.Pattern ?? @base.Pattern,
            PatternScale = source.PatternScale switch
            {
                null => @base.PatternScale,
                > 0 and var scale when f32.IsFinite(scale) => scale,
                var scale => throw new InvalidDataException($"{context}: patternScale is {scale}, but has to be above 0."),
            },
            Wetness = source.Wetness switch
            {
                null => @base.Wetness,
                >= 0 and <= 1 and var wetness => wetness,
                var wetness => throw new InvalidDataException($"{context}: wetness is {wetness}, but has to be from 0 to 1."),
            },
            Retroreflection = source.Retroreflection switch
            {
                null => @base.Retroreflection,
                >= 0 and <= 1 and var share => share,
                var share => throw new InvalidDataException($"{context}: retroreflection is {share}, but has to be from 0 to 1."),
            },
            Sheen = Color(source.Sheen, @base.Sheen, "sheen", context),
            SheenRoughness = Within(source.SheenRoughness, @base.SheenRoughness, 0, 1, "sheenRoughness", context),
            Clearcoat = Within(source.Clearcoat, @base.Clearcoat, 0, 1, "clearcoat", context),
            ClearcoatRoughness = Within(source.ClearcoatRoughness, @base.ClearcoatRoughness, 0, 1, "clearcoatRoughness", context),
            Iridescence = Within(source.Iridescence, @base.Iridescence, 0, 1, "iridescence", context),
            FilmThickness = Within(source.FilmThickness, @base.FilmThickness, 0, 5000, "filmThickness", context),
            FilmVariation = Within(source.FilmVariation, @base.FilmVariation, 0, 5000, "filmVariation", context),
            Strands = Within(source.Strands, @base.Strands, 0, 1, "strands", context),
            Subsurface = Color(source.Subsurface, @base.Subsurface, "subsurface", context),
            Knit = Within(source.Knit, @base.Knit, 0, 1, "knit", context),
            UnderColor = Color(source.UnderColor, @base.UnderColor, "underColor", context),
        };

    private static f32 Within(f32? value, f32 from, f32 least, f32 most, string name, string context) =>
        value is not { } set ? from
        : set >= least && set <= most ? set
        : throw new InvalidDataException($"{context}: {name} is {set}, but has to be from {least} to {most}.");

    private static Vector3 Color(f32[]? values, Vector3 from, string name, string context) => values switch
    {
        null => from,
        [>= 0 and <= 1 and var r, >= 0 and <= 1 and var g, >= 0 and <= 1 and var b] => new Vector3(r, g, b),
        _ => throw new InvalidDataException($"{context}: {name} needs 3 numbers from 0 to 1."),
    };

    /// <param name="uv">The UV set; null for the base's, or the first one for a texture of its own.</param>
    private static TextureRef Slot(string? file, i32? uv, TextureRef from, TextureKind kind, Func<string, TextureKind, AssetId> texture)
    {
        if (uv is < 0 or > 1) throw new InvalidDataException($"There is no UV set {uv}, only 0 and 1.");
        var slot = file is null ? from : file.Length == 0 ? default : texture(file, kind);
        return slot.IsEmpty || uv is null ? slot : slot with { TexCoord = (u8)uv };
    }
}
