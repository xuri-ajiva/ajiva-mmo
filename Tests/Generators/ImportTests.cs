using System;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Tests.Generators;

public sealed class ImportTests
{
    private const string SharedUniformSource = """
        using Engine.Generators;
        using GlmSharp;

        namespace TestShaders;

        [GenerateWgsl]
        public partial struct SharedParams(
            vec3 tint,
            f32 gain
        );
        """;

    private const string SharedHelperSource = """
        using Engine.Generators;
        using GlmSharp;

        namespace TestShaders;

        using static Engine.Client.Renderer.Wgsl.BuiltIn;

        [GenerateWgsl]
        public static partial class SharedMath
        {
            public static vec3 ApplyTint(SharedParams p, vec3 color)
            {
                return color * p.Tint * p.Gain;
            }
        }
        """;

    [Fact]
    public void Shader_imports_shared_struct_and_helper_using_per_type_wgsl_constants()
    {
        const string shader = """
            using Engine.Generators;
            using GlmSharp;

            namespace TestShaders;

            using static Engine.Client.Renderer.Wgsl.BuiltIn;

            [GenerateShader]
            [WgslImport(typeof(SharedParams))]
            [WgslImport(typeof(SharedMath))]
            public partial class TintedShader
            {
                public partial struct Varyings([Builtin("position")] vec4 position);

                [Group(0), BindingMode(BindingType.Uniform)]
                private SharedParams ub;

                [VertexShader]
                public Varyings vs_main([Builtin("vertex_index")] u32 i)
                {
                    return new Varyings(vec4(0.0f));
                }

                [FragmentShader]
                public vec4 fs_main(Varyings v)
                {
                    return vec4(SharedMath.ApplyTint(ub, vec3(1.0f)), 1.0f);
                }
            }
            """;

        const string probe = """
            public static class MapProbe
            {
                public static int[] Map(Engine.Client.Renderer.Wgsl.IWgslShader shader) => shader.ShaderSourceMap.ToArray();
            }
            """;

        var run = ShaderHarness.Run("WebGpuSharp", SharedUniformSource, SharedHelperSource, shader, probe);
        run.AssertClean();

        // Generated shader composes small per-type WgslSource constants instead of duplicating them verbatim.
        var generated = run.Generated("TintedShader.g.cs");
        Assert.Contains("global::TestShaders.SharedParams.WgslSource", generated);
        Assert.Contains("global::TestShaders.SharedMath.WgslSource", generated);

        var assembly = run.Load();
        var shaderType = assembly.GetType("TestShaders.TintedShader")!;
        var instance = Activator.CreateInstance(shaderType)!;
        var wgsl = (string)shaderType.GetProperty("ShaderSource")!.GetValue(instance)!;
        var map = (int[])assembly.GetType("MapProbe")!.GetMethod("Map")!.Invoke(null, [instance])!;
        Assert.Contains("struct SharedParams {", wgsl);
        Assert.Contains("fn ApplyTint(", wgsl);
        Assert.Contains("ApplyTint(ub, vec3(1.0f))", wgsl);
        Assert.DoesNotContain("SharedMath.ApplyTint", wgsl);
        // Source map aligns 1:1 with every line in the composed ShaderSource.
        Assert.Equal(wgsl.Split('\n').Length, map.Length);
    }

    [Fact]
    public void Shader_can_import_shared_vertex_input_struct_with_packed_format()
    {
        const string vertexSource = """
            using Engine.Generators;
            using GlmSharp;

            namespace TestShaders;

            [GenerateWgsl, VertexInput]
            public partial struct SharedVertex(
                vec3 position,
                [VertexFormat(VertexInputFormat.Unorm8x4)] vec4 color
            );
            """;

        const string shaderSource = """
            using Engine.Generators;
            using GlmSharp;

            namespace TestShaders;

            using static Engine.Client.Renderer.Wgsl.BuiltIn;

            [GenerateShader]
            [WgslImport(typeof(SharedVertex))]
            public partial class SharedVertexShader
            {
                public partial struct Varyings([Builtin("position")] vec4 position, vec4 color);

                [VertexShader]
                public Varyings vs_main(SharedVertex v)
                {
                    return new Varyings(vec4(v.Position, 1.0f), v.Color);
                }

                [FragmentShader]
                public vec4 fs_main(Varyings v)
                {
                    return v.Color;
                }
            }
            """;

        var run = ShaderHarness.Run("WebGpuSharp", vertexSource, shaderSource);
        run.AssertClean();

        var assembly = run.Load();
        var vertexType = assembly.GetType("TestShaders.SharedVertex")!;
        Assert.NotNull(vertexType.GetNestedType("Packed"));
        var wgsl = (string)vertexType.GetField("WgslSource")!.GetRawConstantValue()!;
        Assert.Contains("@location(0)", wgsl);
        Assert.Contains("@location(1)", wgsl);

        var shaderType = assembly.GetType("TestShaders.SharedVertexShader")!;
        var shader = Activator.CreateInstance(shaderType)!;
        var layouts = (WebGpuSharp.VertexBufferLayout[])shaderType.GetMethod("GetVertexBufferLayout")!
            .Invoke(shader, [WebGpuSharp.VertexStepMode.Vertex])!;
        Assert.Single(layouts);
        Assert.Equal(16UL, layouts[0].ArrayStride); // vec3 (12) + Unorm8x4 (4)
    }

    [Fact]
    public void Transitive_import_attribute_on_GenerateWgsl_is_rejected()
    {
        const string invalidHelper = """
            using Engine.Generators;

            namespace TestShaders;

            [GenerateWgsl]
            [WgslImport(typeof(SharedParams))]
            public static partial class ChainedHelper
            {
                public static f32 GetGain(SharedParams p)
                {
                    return p.Gain;
                }
            }
            """;

        var run = ShaderHarness.Run("WebGpuSharp", SharedUniformSource, invalidHelper);
        Assert.Contains(run.GeneratorDiagnostics, d => d.Id == "WGSL025" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Cross_helper_call_between_GenerateWgsl_classes_is_rejected()
    {
        const string secondHelper = """
            using Engine.Generators;
            using GlmSharp;

            namespace TestShaders;

            [GenerateWgsl]
            public static partial class SecondHelper
            {
                public static vec3 CallOther(SharedParams p, vec3 c)
                {
                    return SharedMath.ApplyTint(p, c);
                }
            }
            """;

        var run = ShaderHarness.Run("WebGpuSharp", SharedUniformSource, SharedHelperSource, secondHelper);
        Assert.Contains(run.GeneratorDiagnostics, d => d.Id == "WGSL029" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Missing_direct_import_of_struct_required_by_helper_is_rejected()
    {
        const string shaderMissingStruct = """
            using Engine.Generators;
            using GlmSharp;

            namespace TestShaders;

            using static Engine.Client.Renderer.Wgsl.BuiltIn;

            [GenerateShader]
            [WgslImport(typeof(SharedMath))]
            public partial class MissingStructShader
            {
                public partial struct Varyings([Builtin("position")] vec4 position);

                [VertexShader]
                public Varyings vs_main([Builtin("vertex_index")] u32 i)
                {
                    return new Varyings(vec4(0.0f));
                }

                [FragmentShader]
                public vec4 fs_main(Varyings v)
                {
                    return vec4(SharedMath.ApplyTint(new SharedParams(vec3(1.0f), 1.0f), vec3(1.0f)), 1.0f);
                }
            }
            """;

        var run = ShaderHarness.Run("WebGpuSharp", SharedUniformSource, SharedHelperSource, shaderMissingStruct);
        Assert.Contains(run.GeneratorDiagnostics, d => d.Id == "WGSL028" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Helper_body_change_keeps_InterfaceHash_while_struct_layout_change_updates_it()
    {
        const string shader = """
            using Engine.Generators;
            using GlmSharp;

            namespace TestShaders;

            using static Engine.Client.Renderer.Wgsl.BuiltIn;

            [GenerateShader]
            [WgslImport(typeof(SharedParams))]
            [WgslImport(typeof(SharedMath))]
            public partial class HashTestShader
            {
                public partial struct Varyings([Builtin("position")] vec4 position);

                [Group(0), BindingMode(BindingType.Uniform)]
                private SharedParams ub;

                [VertexShader]
                public Varyings vs_main([Builtin("vertex_index")] u32 i)
                {
                    return new Varyings(vec4(0.0f));
                }

                [FragmentShader]
                public vec4 fs_main(Varyings v)
                {
                    return vec4(SharedMath.ApplyTint(ub, vec3(1.0f)), 1.0f);
                }
            }
            """;

        var modifiedHelper = SharedHelperSource.Replace("p.Gain;", "p.Gain * 2.0f;");
        var modifiedStruct = SharedUniformSource.Replace("f32 gain", "f32 gain, vec4 extra");

        ulong HashOf(string u, string h)
        {
            var run = ShaderHarness.Run("WebGpuSharp", u, h, shader);
            run.AssertClean();
            var type = run.Load().GetType("TestShaders.HashTestShader")!;
            return (ulong)type.GetProperty("InterfaceHash")!.GetValue(Activator.CreateInstance(type)!)!;
        }

        var baseline = HashOf(SharedUniformSource, SharedHelperSource);
        Assert.Equal(baseline, HashOf(SharedUniformSource, modifiedHelper));
        Assert.NotEqual(baseline, HashOf(modifiedStruct, SharedHelperSource));
    }

    [Fact]
    public void Imported_helper_using_only_textureLoad_preserves_UnfilterableFloat_sample_type()
    {
        const string helper = """
            using Engine.Generators;
            using GlmSharp;

            namespace TestShaders;

            using static Engine.Client.Renderer.Wgsl.BuiltIn;

            [GenerateWgsl]
            public static partial class LoadHelper
            {
                public static f32 ReadTexel(texture_2d<f32> tex, uvec2 coord)
                {
                    return textureLoad(tex, coord, 0).r;
                }
            }
            """;

        const string shader = """
            using Engine.Generators;
            using GlmSharp;

            namespace TestShaders;

            using static Engine.Client.Renderer.Wgsl.BuiltIn;

            [GenerateShader]
            [WgslImport(typeof(LoadHelper))]
            public partial class UnfilterableTestShader
            {
                [Group(0)] private readonly texture_2d<f32> uDepth = null!;

                [ComputeShader]
                [WorkgroupSize(1)]
                public void main([Builtin("global_invocation_id")] uvec3 id)
                {
                    var v = LoadHelper.ReadTexel(uDepth, id.xy);
                    if (v > 0.0f) { }
                }
            }
            """;

        var run = ShaderHarness.Run("WebGpuSharp", helper, shader);
        run.AssertClean();
        var generated = run.Generated("UnfilterableTestShader.g.cs");
        Assert.Contains("TextureSampleType.UnfilterableFloat", generated);
    }
}
