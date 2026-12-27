using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Engine.Generators.Wgsl;

/// <summary>The scalar type a vertex attribute arrives as in the shader.</summary>
internal enum ComponentKind
{
    Float,
    Uint,
    Sint,
}

/// <summary>How one component is stored in the vertex buffer.</summary>
internal enum ComponentEncoding
{
    /// <summary>32-bit float, uint or int, stored as the shader sees it.</summary>
    Native32,
    Unorm,
    Snorm,
    Uint,
    Sint,
    Half,
}

/// <summary>
/// One WebGPU vertex format. <see cref="Bits"/> lists the components in memory order from the lowest byte, which is
/// how WebGPU reads them (little-endian).
/// </summary>
internal sealed class VertexFormatInfo(string name, ComponentKind kind, ComponentEncoding encoding, int[] bits,
    bool bgra = false)
{
    public string Name { get; } = name;
    public ComponentKind Kind { get; } = kind;
    public ComponentEncoding Encoding { get; } = encoding;
    public int[] Bits { get; } = bits;

    /// <summary>Unorm8x4BGRA: memory holds b, g, r, a while the shader receives r, g, b, a.</summary>
    public bool Bgra { get; } = bgra;

    public int Components => Bits.Length;
    public bool IsPacked => Encoding != ComponentEncoding.Native32;

    /// <summary>The C# type that has the format's exact size, used as the generated field type for packed formats.</summary>
    public string StorageType => Bits.Sum() switch
    {
        8 => "byte",
        16 => "ushort",
        32 => "uint",
        _ => "ulong",
    };
}

internal static class VertexFormats
{
    private static readonly VertexFormatInfo[] All = BuildTable();
    private static readonly Dictionary<string, VertexFormatInfo> ByName = All.ToDictionary(f => f.Name);

    public static bool TryGet(string name, out VertexFormatInfo format) => ByName.TryGetValue(name, out format!);

    /// <summary>
    /// The enum users pass to <c>[VertexFormat(...)]</c>. Member names match WebGPU's <c>VertexFormat</c>, so generated
    /// code can refer to the API enum by the same name.
    /// </summary>
    public static string EnumSource(string enumName)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"public enum {enumName}");
        builder.AppendLine("{");
        foreach (var format in All)
            builder.AppendLine($"    {format.Name},");
        builder.Append('}');
        return builder.ToString();
    }

    /// <summary>
    /// Reads a shader-side C# type such as <c>vec4</c>, <c>uvec2</c> or <c>float</c>. Returns false for types that
    /// can't be vertex inputs.
    /// </summary>
    public static bool TryParseShaderType(string typeName, out ComponentKind kind, out int components)
    {
        (kind, components) = typeName switch
        {
            "float" or "f32" or "Single" => (ComponentKind.Float, 1),
            "uint" or "u32" or "UInt32" => (ComponentKind.Uint, 1),
            "int" or "i32" or "Int32" => (ComponentKind.Sint, 1),
            "vec2" or "vec2f" or "Vector2" => (ComponentKind.Float, 2),
            "vec3" or "vec3f" or "Vector3" => (ComponentKind.Float, 3),
            "vec4" or "vec4f" or "Vector4" => (ComponentKind.Float, 4),
            "uvec2" or "vec2u" => (ComponentKind.Uint, 2),
            "uvec3" or "vec3u" => (ComponentKind.Uint, 3),
            "uvec4" or "vec4u" => (ComponentKind.Uint, 4),
            "ivec2" or "vec2i" => (ComponentKind.Sint, 2),
            "ivec3" or "vec3i" => (ComponentKind.Sint, 3),
            "ivec4" or "vec4i" => (ComponentKind.Sint, 4),
            _ => ((ComponentKind)(-1), 0),
        };
        return components > 0;
    }

    /// <summary>The unpacked 32-bit format for a shader type: what a field gets without <c>[VertexFormat]</c>.</summary>
    public static VertexFormatInfo Native(ComponentKind kind, int components)
    {
        var prefix = kind switch
        {
            ComponentKind.Float => "Float32",
            ComponentKind.Uint => "Uint32",
            _ => "Sint32",
        };
        return ByName[components == 1 ? prefix : $"{prefix}x{components}"];
    }

    /// <summary>
    /// A static method that packs a value of <paramref name="shaderType"/> into <paramref name="format"/>'s storage,
    /// for the generated field initializer. Out-of-range values are clamped for normalized formats and truncated to
    /// the component width for integer formats.
    /// </summary>
    public static string PackMethod(VertexFormatInfo format, string shaderType, int components)
    {
        string[] fields = ["x", "y", "z", "w"];
        var order = Enumerable.Range(0, format.Components).ToArray();
        if (format.Bgra) (order[0], order[2]) = (order[2], order[0]);

        var parts = new List<string>();
        var shift = 0;
        for (var i = 0; i < format.Components; i++)
        {
            var component = components == 1 ? "value" : $"value.{fields[order[i]]}";
            parts.Add($"((ulong)({Encode(format.Encoding, format.Bits[i], component)}) << {shift})");
            shift += format.Bits[i];
        }

        return $"private static {format.StorageType} {PackMethodName(format)}({shaderType} value) => " +
               $"unchecked(({format.StorageType})({string.Join(" | ", parts)}));";
    }

    public static string PackMethodName(VertexFormatInfo format) => $"Pack{format.Name}";

    private static string Encode(ComponentEncoding encoding, int bits, string component)
    {
        var mask = (1UL << bits) - 1;
        return encoding switch
        {
            ComponentEncoding.Unorm =>
                $"(uint)global::System.MathF.Round(global::System.Math.Clamp({component}, 0f, 1f) * {mask}f)",
            ComponentEncoding.Snorm =>
                $"(uint)(int)global::System.MathF.Round(global::System.Math.Clamp({component}, -1f, 1f) * {mask >> 1}f) & {mask}u",
            ComponentEncoding.Half => $"{PackedVertexStruct.HalfBitsName}({component})",
            ComponentEncoding.Uint or ComponentEncoding.Sint => $"(uint){component} & {mask}u",
            _ => throw new System.ArgumentOutOfRangeException(nameof(encoding), encoding, "Not a packed encoding."),
        };
    }

    private static VertexFormatInfo[] BuildTable()
    {
        var table = new List<VertexFormatInfo>();

        void Add(string name, ComponentKind kind, ComponentEncoding encoding, int bits, int components) =>
            table.Add(new VertexFormatInfo(name, kind, encoding, Enumerable.Repeat(bits, components).ToArray()));

        foreach (var (prefix, kind, encoding, bits) in new[]
                 {
                     ("Uint8", ComponentKind.Uint, ComponentEncoding.Uint, 8),
                     ("Sint8", ComponentKind.Sint, ComponentEncoding.Sint, 8),
                     ("Unorm8", ComponentKind.Float, ComponentEncoding.Unorm, 8),
                     ("Snorm8", ComponentKind.Float, ComponentEncoding.Snorm, 8),
                     ("Uint16", ComponentKind.Uint, ComponentEncoding.Uint, 16),
                     ("Sint16", ComponentKind.Sint, ComponentEncoding.Sint, 16),
                     ("Unorm16", ComponentKind.Float, ComponentEncoding.Unorm, 16),
                     ("Snorm16", ComponentKind.Float, ComponentEncoding.Snorm, 16),
                     ("Float16", ComponentKind.Float, ComponentEncoding.Half, 16),
                 })
        {
            Add(prefix, kind, encoding, bits, 1);
            Add($"{prefix}x2", kind, encoding, bits, 2);
            Add($"{prefix}x4", kind, encoding, bits, 4);
        }

        foreach (var (prefix, kind) in new[]
                 {
                     ("Float32", ComponentKind.Float), ("Uint32", ComponentKind.Uint), ("Sint32", ComponentKind.Sint),
                 })
        {
            Add(prefix, kind, ComponentEncoding.Native32, 32, 1);
            for (var components = 2; components <= 4; components++)
                Add($"{prefix}x{components}", kind, ComponentEncoding.Native32, 32, components);
        }

        table.Add(new VertexFormatInfo("Unorm10_10_10_2", ComponentKind.Float, ComponentEncoding.Unorm, [10, 10, 10, 2]));
        table.Add(new VertexFormatInfo("Snorm10_10_10_2", ComponentKind.Float, ComponentEncoding.Snorm, [10, 10, 10, 2]));
        table.Add(new VertexFormatInfo("Unorm8x4BGRA", ComponentKind.Float, ComponentEncoding.Unorm, [8, 8, 8, 8],
            bgra: true));
        return table.ToArray();
    }
}

/// <summary>
/// Emits <c>{Struct}.Packed</c>: the vertex buffer layout of a vertex input struct that uses packed formats. Fields
/// keep the order and names of the shader struct, packed ones with the format's storage type, so
/// <c>Marshal.OffsetOf</c> on it gives the attribute offsets.
/// </summary>
internal static class PackedVertexStruct
{
    public const string Name = "Packed";
    public const string HalfBitsName = "HalfBits";

    /// <param name="format">The packed format, or null for a field stored as its shader type.</param>
    public sealed class Field(string fieldName, string parameterName, string shaderType, VertexFormatInfo? format)
    {
        public string FieldName { get; } = fieldName;
        public string ParameterName { get; } = parameterName;
        public string ShaderType { get; } = shaderType;
        public VertexFormatInfo? Format { get; } = format;
    }

    public static string Source(string structName, IReadOnlyList<Field> fields)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"/// <summary>The vertex buffer layout of <see cref=\"{structName}\"/>, with packed attributes in their storage types.</summary>");
        builder.AppendLine($"public struct {Name}");
        builder.AppendLine("{");
        foreach (var field in fields)
            builder.AppendLine($"    public {field.Format?.StorageType ?? field.ShaderType} {field.FieldName};");

        var parameters = string.Join(", ", fields.Select(field => $"{field.ShaderType} {field.ParameterName}"));
        builder.AppendLine($"    public {Name}({parameters})");
        builder.AppendLine("    {");
        foreach (var field in fields)
        {
            var value = field.Format is { } format
                ? $"{VertexFormats.PackMethodName(format)}({field.ParameterName})"
                : field.ParameterName;
            builder.AppendLine($"        {field.FieldName} = {value};");
        }

        builder.AppendLine("    }");
        builder.AppendLine(
            $"    public static implicit operator {Name}({structName} value) => new({string.Join(", ", fields.Select(field => $"value.{field.FieldName}"))});");

        var emitted = new HashSet<string>();
        foreach (var field in fields)
        {
            if (field.Format is not { } format || !emitted.Add($"{format.Name}({field.ShaderType})")) continue;
            VertexFormats.TryParseShaderType(field.ShaderType, out _, out var components);
            builder.AppendLine("    " + VertexFormats.PackMethod(format, field.ShaderType, components));
        }

        if (fields.Any(field => field.Format?.Encoding == ComponentEncoding.Half))
            builder.AppendLine(HalfBitsSource);

        builder.Append('}');
        return builder.ToString();
    }

    // IEEE 754 binary32 to binary16, rounding to nearest even. Written out because GlmSharp also defines a System.Half,
    // which makes the BCL type ambiguous in shader projects.
    private const string HalfBitsSource =
        """
            private static uint HalfBits(float value)
            {
                var bits = global::System.BitConverter.SingleToUInt32Bits(value);
                var sign = (bits >> 16) & 0x8000u;
                var exponent = (int)((bits >> 23) & 0xFFu);
                var mantissa = bits & 0x7FFFFFu;
                if (exponent == 0xFF) return sign | 0x7C00u | (mantissa != 0 ? 0x200u : 0u);
                var halfExponent = exponent - 127 + 15;
                if (halfExponent >= 0x1F) return sign | 0x7C00u;
                if (halfExponent <= 0)
                {
                    if (halfExponent < -10) return sign;
                    mantissa |= 0x800000u;
                    var shift = 14 - halfExponent;
                    var subnormal = mantissa >> shift;
                    var rest = mantissa & ((1u << shift) - 1);
                    var halfway = 1u << (shift - 1);
                    if (rest > halfway || (rest == halfway && (subnormal & 1u) != 0)) subnormal++;
                    return sign | subnormal;
                }

                var result = sign | ((uint)halfExponent << 10) | (mantissa >> 13);
                var remainder = mantissa & 0x1FFFu;
                if (remainder > 0x1000u || (remainder == 0x1000u && (result & 1u) != 0)) result++;
                return result;
            }
        """;
}
