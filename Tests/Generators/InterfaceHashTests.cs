using System;
using Xunit;

namespace Tests.Generators;

/// <summary>
/// <c>InterfaceHash</c> separates WGSL a client can take without a rebuild (function bodies) from changes to the
/// generated C# (bindings, structs, entry points), and <c>WithSource</c> swaps the text in.
/// </summary>
public sealed class InterfaceHashTests
{
    private const string Probe = """
                                 using Engine.Client.Renderer.Wgsl;
                                 public static class Probe
                                 {
                                     public static ulong Hash(object shader) => ((IWgslShader)shader).InterfaceHash;
                                     public static IWgslShader With(object shader, string wgsl) => ((IWgslShader)shader).WithSource(wgsl);
                                     public static int MapLength(IWgslShader shader) => shader.ShaderSourceMap.Length;
                                 }
                                 """;

    private static readonly string Gizmo = ShaderHarness.ReadShader("GizmoShader.wgsl.cs");
    private static readonly Lazy<ulong> GizmoHash = new(() => Hash(Gizmo));

    private static (Type Probe, object Shader) Build(string source)
    {
        var assembly = ShaderHarness.RunRendererShader("WebGpuSharp", source, Probe).Load();
        return (assembly.GetType("Probe")!, Activator.CreateInstance(assembly.GetType("Engine.Client.Renderer.Wgsl.GizmoShader")!)!);
    }

    private static ulong Hash(string source)
    {
        var (probe, shader) = Build(source);
        return (ulong)probe.GetMethod("Hash")!.Invoke(null, [shader])!;
    }

    private static string Edit(string source, string from, string to)
    {
        Assert.Contains(from, source);
        return source.Replace(from, to);
    }

    [Fact]
    public void A_changed_function_body_keeps_the_hash()
    {
        Assert.Equal(GizmoHash.Value, Hash(Edit(Gizmo, "vec4(a.Position, 1.0f)", "vec4(a.Position, 1.5f)")));
    }

    [Theory]
    [InlineData("// A plain comment.")]
    [InlineData("/// <summary>A doc comment, which a build parses and hot reload doesn't.</summary>")]
    public void A_comment_on_a_struct_keeps_the_hash(string comment)
    {
        Assert.Equal(GizmoHash.Value, Hash(Edit(Gizmo, "    public partial struct SceneUniform(",
            $"    {comment}\n    public partial struct SceneUniform(")));
    }

    [Theory]
    [InlineData("[Group(0), BindingMode(BindingType.Uniform)]", "[Group(1), BindingMode(BindingType.Uniform)]")]
    [InlineData("f32 gizmoPixelSize,", "f32 gizmoPixelSize, f32 extra,")]
    [InlineData("public Varyings vs_main(", "public Varyings vs_other(")]
    public void A_changed_binding_struct_or_entry_point_changes_the_hash(string from, string to)
    {
        Assert.NotEqual(GizmoHash.Value, Hash(Edit(Gizmo, from, to)));
    }

    [Fact]
    public void WithSource_makes_a_new_instance_with_that_text_and_no_source_map()
    {
        var (probe, shader) = Build(Gizmo);
        var replaced = probe.GetMethod("With")!.Invoke(null, [shader, "// other"])!;

        Assert.NotSame(shader, replaced);
        Assert.Equal(shader.GetType(), replaced.GetType());
        Assert.Equal("// other", replaced.GetType().GetProperty("ShaderSource")!.GetValue(replaced));
        Assert.Equal("", replaced.GetType().GetProperty("ShaderSourceFile")!.GetValue(replaced));
        Assert.Equal(0, (int)probe.GetMethod("MapLength")!.Invoke(null, [replaced])!);
        Assert.NotEqual(0, (int)probe.GetMethod("MapLength")!.Invoke(null, [shader])!);
    }
}
