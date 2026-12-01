using System.IO;
using System.Linq;
using Xunit;

namespace WgslGenerator.Tests;

public sealed class GeneratedBindingsTests
{
    public static TheoryData<string, string> ShadersAndApis()
    {
        var data = new TheoryData<string, string>();
        foreach (var file in Directory.GetFiles(ShaderHarness.ShaderDirectory, "*.wgsl.cs").Select(Path.GetFileName))
        foreach (var api in new[] { "WebGpuSharp", "Silk" })
            data.Add(file!, api);
        return data;
    }

    [Theory]
    [MemberData(nameof(ShadersAndApis))]
    public void RendererShader_CompilesForApi(string shaderFile, string api)
    {
        var run = ShaderHarness.Run(api, ShaderHarness.ReadShader(shaderFile));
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
}
