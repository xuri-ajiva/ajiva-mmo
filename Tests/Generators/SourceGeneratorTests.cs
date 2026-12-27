using System.IO;
using System.Linq;
using Xunit;

namespace Tests.Generators;

public sealed class GeneratedBindingsTests
{
    // Building Engine.Client.Renderer and the hot reload tests compile every shader; these cover each kind once.
    [Theory]
    [InlineData("PbrForwardShader.wgsl.cs")] // Vertex and fragment, textures, samplers and storage buffers.
    [InlineData("MeshletCullShader.wgsl.cs")] // Compute with writable storage buffers.
    [InlineData("SkyShader.wgsl.cs")] // Compute with storage textures.
    [InlineData("ImGuiShader.wgsl.cs")] // Packed vertex formats.
    public void RendererShader_Compiles(string shaderFile)
    {
        var run = ShaderHarness.RunRendererShader("WebGpuSharp", ShaderHarness.ReadShader(shaderFile));
        run.AssertClean();
    }

    [Fact]
    public void UnsetApi_DefaultsToWebGpuSharp()
    {
        var run = ShaderHarness.RunRendererShader(null, ShaderHarness.ReadShader("ObjectSamplingShader.wgsl.cs"));
        run.AssertClean();
        Assert.Contains("global::WebGpuSharp.Device", run.Generated("ObjectSamplingShader.g.cs"));
    }

    [Fact]
    public void UnknownApi_ReportsWgsl020()
    {
        var run = ShaderHarness.RunRendererShader("Vulkan", ShaderHarness.ReadShader("ObjectSamplingShader.wgsl.cs"));
        Assert.Contains(run.GeneratorDiagnostics, diagnostic => diagnostic.Id == "WGSL020");
    }

    [Fact]
    public void ComputeShaderBindings_AreVisibleOnlyToComputeStage()
    {
        var source = ShaderHarness.RunRendererShader("WebGpuSharp", ShaderHarness.ReadShader("ObjectSamplingShader.wgsl.cs"))
            .Generated("ObjectSamplingShader.g.cs");

        var entries = source.Split(["new global::WebGpuSharp.BindGroupLayoutEntry"], System.StringSplitOptions.None);
        var storageEntry = entries.Single(entry => entry.Contains("BufferBindingType.Storage"));
        Assert.DoesNotContain("ShaderStage.Vertex", storageEntry);
        Assert.DoesNotContain("ShaderStage.Fragment", storageEntry);
        Assert.Contains("ShaderStage.Compute", storageEntry);

        var uniformEntry = entries.Single(entry => entry.Contains("BufferBindingType.Uniform"));
        Assert.DoesNotContain("ShaderStage.Vertex", uniformEntry);
        Assert.DoesNotContain("ShaderStage.Fragment", uniformEntry);
        Assert.Contains("ShaderStage.Compute", uniformEntry);
    }

    [Fact]
    public void ShaderSource_IsWgsl()
    {
        var assembly = ShaderHarness.RunRendererShader("WebGpuSharp", ShaderHarness.ReadShader("DeferredShader.wgsl.cs")).Load();
        var type = assembly.GetType("Engine.Client.Renderer.Wgsl.DeferredShader");
        Assert.NotNull(type);

        var source = type.GetProperty("ShaderSource")?.GetValue(System.Activator.CreateInstance(type)) as string;
        Assert.NotNull(source);
        Assert.Contains("@vertex", source);
        Assert.Contains("@fragment", source);
    }

    [Fact]
    public void ShaderSourceMap_PointsEachWgslLineAtItsCSharpLine()
    {
        const string probe = """
                             public static class SourceMapProbe
                             {
                                 public static int[] Map(Engine.Client.Renderer.Wgsl.IWgslShader shader) => shader.ShaderSourceMap.ToArray();
                             }
                             """;
        var csharp = ShaderHarness.ReadShader("GizmoShader.wgsl.cs").Split('\n');
        var assembly = ShaderHarness.RunRendererShader("WebGpuSharp", ShaderHarness.ReadShader("GizmoShader.wgsl.cs"), probe).Load();
        var shader = System.Activator.CreateInstance(assembly.GetType("Engine.Client.Renderer.Wgsl.GizmoShader")!)!;
        var wgsl = ((string)shader.GetType().GetProperty("ShaderSource")!.GetValue(shader)!).Split('\n');
        var map = (int[])assembly.GetType("SourceMapProbe")!.GetMethod("Map")!.Invoke(null, [shader])!;

        Assert.Equal(wgsl.Length, map.Length);
        string CSharpLineOf(string wgslLine) => csharp[map[System.Array.FindIndex(wgsl, line => line.Contains(wgslLine))] - 1];
        Assert.Contains("var worldPos = instanceTransform", CSharpLineOf("let worldPos = instanceTransform"));
        Assert.Contains("mat4 projection", CSharpLineOf("Projection: mat4x4<f32>"));
        Assert.Equal(0, map[0]);
    }
}
