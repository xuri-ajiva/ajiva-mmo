using System.IO;
using System.Linq;
using Xunit;

namespace WgslGenerator.Tests;

public sealed class GeneratedBindingsTests
{
    public static TheoryData<string> Shaders()
    {
        var data = new TheoryData<string>();
        foreach (var file in Directory.GetFiles(ShaderHarness.ShaderDirectory, "*.wgsl.cs").Select(Path.GetFileName))
            data.Add(file!);
        return data;
    }

    [Theory]
    [MemberData(nameof(Shaders))]
    public void RendererShader_Compiles(string shaderFile)
    {
        var run = ShaderHarness.Run("WebGpuSharp", ShaderHarness.ReadShader(shaderFile));
        run.AssertClean();
    }

    [Fact]
    public void UnsetApi_DefaultsToWebGpuSharp()
    {
        var run = ShaderHarness.Run(null, ShaderHarness.ReadShader("ObjectSamplingShader.wgsl.cs"));
        run.AssertClean();
        Assert.Contains("global::WebGpuSharp.Device", run.Generated("ObjectSamplingShader.g.cs"));
    }

    [Fact]
    public void UnknownApi_ReportsWgsl020()
    {
        var run = ShaderHarness.Run("Vulkan", ShaderHarness.ReadShader("ObjectSamplingShader.wgsl.cs"));
        Assert.Contains(run.GeneratorDiagnostics, diagnostic => diagnostic.Id == "WGSL020");
    }

    [Fact]
    public void WritableStorageBuffer_IsNotVisibleToTheVertexStage()
    {
        var source = ShaderHarness.Run("WebGpuSharp", ShaderHarness.ReadShader("ObjectSamplingShader.wgsl.cs"))
            .Generated("ObjectSamplingShader.g.cs");

        var entries = source.Split(["new global::WebGpuSharp.BindGroupLayoutEntry"], System.StringSplitOptions.None);
        var storageEntry = entries.Single(entry => entry.Contains("BufferBindingType.Storage"));
        Assert.DoesNotContain("ShaderStage.Vertex", storageEntry);
        Assert.Contains("ShaderStage.Fragment | global::WebGpuSharp.ShaderStage.Compute", storageEntry);

        var uniformEntry = entries.Single(entry => entry.Contains("BufferBindingType.Uniform"));
        Assert.Contains("ShaderStage.Vertex", uniformEntry);
    }

    [Fact]
    public void ShaderSource_IsWgsl()
    {
        var assembly = ShaderHarness.Run("WebGpuSharp", ShaderHarness.ReadShader("DeferredShader.wgsl.cs")).Load();
        var type = assembly.GetType("Client.Wgsl.DeferredShader");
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
                                 public static int[] Map(Client.Wgsl.IWgslShader shader) => shader.ShaderSourceMap.ToArray();
                             }
                             """;
        var csharp = ShaderHarness.ReadShader("GizmoShader.wgsl.cs").Split('\n');
        var assembly = ShaderHarness.Run("WebGpuSharp", ShaderHarness.ReadShader("GizmoShader.wgsl.cs"), probe).Load();
        var shader = System.Activator.CreateInstance(assembly.GetType("Client.Wgsl.GizmoShader")!)!;
        var wgsl = ((string)shader.GetType().GetProperty("ShaderSource")!.GetValue(shader)!).Split('\n');
        var map = (int[])assembly.GetType("SourceMapProbe")!.GetMethod("Map")!.Invoke(null, [shader])!;

        Assert.Equal(wgsl.Length, map.Length);
        string CSharpLineOf(string wgslLine) => csharp[map[System.Array.FindIndex(wgsl, line => line.Contains(wgslLine))] - 1];
        Assert.Contains("var worldPos = instanceTransform", CSharpLineOf("let worldPos = instanceTransform"));
        Assert.Contains("mat4 projection", CSharpLineOf("Projection: mat4x4<f32>"));
        Assert.Equal(0, map[0]);
    }
}
