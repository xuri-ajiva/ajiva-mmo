using System;
using System.Linq;
using System.Runtime.InteropServices;
using GlmSharp;
using Xunit;

namespace Tests.Generators;

public sealed class VertexFormatTests
{
    private const string DefaultVaryings = """
        [Builtin("position")] vec4 position,
        vec4 color
        """;

    private static string Shader(string className, string vertexInputParameters, string vertexBody,
        string varyingsParameters = DefaultVaryings) => $$"""
        using Engine.Generators;
        using GlmSharp;

        namespace Engine.Client.Renderer.Wgsl;

        using static BuiltIn;

        [GenerateShader]
        public partial class {{className}}
        {
            public partial struct VertexInput(
                {{vertexInputParameters}}
            );

            public partial struct Varyings(
                {{varyingsParameters}}
            );

            [VertexShader]
            public Varyings vs_main(VertexInput input)
            {
                {{vertexBody}}
            }

            [FragmentShader]
            public vec4 fs_main(Varyings v)
            {
                return v.Color;
            }
        }
        """;

    /// <summary>The ImGui vertex: position, uv and an RGBA8 color the shader reads as vec4.</summary>
    private static readonly string ImGuiLikeShader = Shader("PackedColorShader",
        """
        vec2 position,
        vec2 uv,
        [VertexFormat(VertexInputFormat.Unorm8x4)] vec4 color
        """,
        "return new Varyings(vec4f(input.Position, 0.0f, 1.0f), input.Color);");

    [Fact]
    public void PackedColor_PackedStructMatchesTheVertexMemoryLayout()
    {
        var assembly = ShaderHarness.Run("WebGpuSharp", ImGuiLikeShader).Load();
        var packed = assembly.GetType("Engine.Client.Renderer.Wgsl.PackedColorShader+VertexInput+Packed")!;

        Assert.Equal(typeof(uint), packed.GetField("Color")!.FieldType);
        Assert.Equal(20, Marshal.SizeOf(packed));
        Assert.Equal(16, (int)Marshal.OffsetOf(packed, "Color"));
    }

    [Fact]
    public void PackedColor_ShaderStructKeepsTheShaderType()
    {
        var assembly = ShaderHarness.Run("WebGpuSharp", ImGuiLikeShader).Load();
        var vertex = assembly.GetType("Engine.Client.Renderer.Wgsl.PackedColorShader+VertexInput")!;
        Assert.Equal(typeof(vec4), vertex.GetField("Color")!.FieldType);
    }

    [Fact]
    public void PackedColor_KeepsTheShaderTypeInWgsl()
    {
        var source = ShaderHarness.Run("WebGpuSharp", ImGuiLikeShader).Generated("PackedColorShader.g.cs");
        Assert.Contains("Color: vec4<f32>", source);
    }

    [Fact]
    public void PackedColor_VertexBufferLayoutUsesTheFormat()
    {
        var assembly = ShaderHarness.Run("WebGpuSharp", ImGuiLikeShader).Load();
        var shaderType = assembly.GetType("Engine.Client.Renderer.Wgsl.PackedColorShader")!;
        var shader = Activator.CreateInstance(shaderType);

        var layouts = (WebGpuSharp.VertexBufferLayout[])shaderType.GetMethod("GetVertexBufferLayout")!
            .Invoke(shader, [WebGpuSharp.VertexStepMode.Vertex])!;

        var layout = Assert.Single(layouts);
        Assert.Equal(20UL, layout.ArrayStride);
        var attributes = layout.Attributes.OrderBy(attribute => attribute.ShaderLocation).ToArray();
        Assert.Equal(
            [WebGpuSharp.VertexFormat.Float32x2, WebGpuSharp.VertexFormat.Float32x2, WebGpuSharp.VertexFormat.Unorm8x4],
            attributes.Select(attribute => attribute.Format));
        Assert.Equal([0UL, 8UL, 16UL], attributes.Select(attribute => attribute.Offset));
    }

    [Fact]
    public void PackedColor_ConstructorPacksTheShaderValue()
    {
        var assembly = ShaderHarness.Run("WebGpuSharp", ImGuiLikeShader).Load();
        var vertex = assembly.GetType("Engine.Client.Renderer.Wgsl.PackedColorShader+VertexInput+Packed")!;

        var value = Activator.CreateInstance(vertex, new vec2(1, 2), new vec2(3, 4), new vec4(1f, 0f, 0.5f, 1f))!;

        // Red in the lowest byte, as ImGui's IM_COL32 stores it.
        Assert.Equal(0xFF8000FFu, vertex.GetField("Color")!.GetValue(value));
    }

    [Fact]
    public void PackMethods_EncodeEachFormat()
    {
        var shader = Shader("PackingShader",
            """
            [VertexFormat(VertexInputFormat.Snorm8x2)] vec2 snorm8,
            [VertexFormat(VertexInputFormat.Float16x2)] vec2 float16,
            [VertexFormat(VertexInputFormat.Unorm8x4BGRA)] vec4 bgra,
            [VertexFormat(VertexInputFormat.Unorm10_10_10_2)] vec4 tenBit,
            [VertexFormat(VertexInputFormat.Uint16x2)] uvec2 uint16,
            [VertexFormat(VertexInputFormat.Sint8x4)] ivec4 sint8,
            [VertexFormat(VertexInputFormat.Unorm8)] float unorm8
            """,
            "return new Varyings(vec4f(input.Snorm8, 0.0f, 1.0f), input.Bgra);");
        var assembly = ShaderHarness.Run("WebGpuSharp", shader).Load();
        var vertex = assembly.GetType("Engine.Client.Renderer.Wgsl.PackingShader+VertexInput+Packed")!;

        var value = Activator.CreateInstance(vertex,
            new vec2(-1f, 1f), new vec2(1f, -2f), new vec4(1f, 0f, 0.5f, 1f), new vec4(1f, 0f, 1f, 1f),
            new uvec2(1, 65535), new ivec4(-1, 2, -128, 127), 0.5f)!;
        object Field(string name) => vertex.GetField(name)!.GetValue(value)!;

        Assert.Equal((ushort)0x7F81, Field("Snorm8"));
        Assert.Equal(0xC0003C00u, Field("Float16"));
        Assert.Equal(0xFFFF0080u, Field("Bgra"));
        Assert.Equal(0xFFF003FFu, Field("TenBit"));
        Assert.Equal(0xFFFF0001u, Field("Uint16"));
        Assert.Equal(0x7F8002FFu, Field("Sint8"));
        Assert.Equal((byte)0x80, Field("Unorm8"));
    }

    [Theory]
    [InlineData("[VertexFormat(VertexInputFormat.Uint8x4)] vec4 color")]
    [InlineData("[VertexFormat(VertexInputFormat.Unorm8x2)] vec4 color")]
    [InlineData("[VertexFormat(VertexInputFormat.Float32x2)] vec4 color")]
    public void MismatchedFormat_ReportsWgsl022(string colorParameter)
    {
        var shader = Shader("MismatchShader", $"vec2 position,\n{colorParameter}",
            "return new Varyings(vec4f(input.Position, 0.0f, 1.0f), input.Color);");
        var run = ShaderHarness.Run("WebGpuSharp", shader);
        Assert.Contains(run.GeneratorDiagnostics, diagnostic => diagnostic.Id == "WGSL022");
    }

    [Fact]
    public void FormatOnVaryings_ReportsWgsl023()
    {
        var shader = Shader("VaryingsFormatShader", "vec2 position, vec4 color",
            "return new Varyings(vec4f(input.Position, 0.0f, 1.0f), input.Color);",
            """
            [Builtin("position")] vec4 position,
            [VertexFormat(VertexInputFormat.Unorm8x4)] vec4 color
            """);

        var run = ShaderHarness.Run("WebGpuSharp", shader);
        Assert.Contains(run.GeneratorDiagnostics, diagnostic => diagnostic.Id == "WGSL023");
    }
}
