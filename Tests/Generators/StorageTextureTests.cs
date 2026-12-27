using Xunit;

namespace Tests.Generators;

public sealed class StorageTextureTests
{
    private const string ShaderFile = "StorageTextureProbeShader.g.cs";

    private const string Shader = """
                                  using Engine.Generators;
                                  using GlmSharp;

                                  namespace Engine.Client.Renderer.Wgsl;

                                  using static BuiltIn;

                                  [GenerateShader]
                                  public partial class StorageTextureProbeShader
                                  {
                                      [Group(0)] private readonly texture_2d<f32> source = null!;
                                      [Group(0)] private readonly texture_2d<f32> sampled = null!;
                                      [Group(0)] private readonly sampler uSampler = null!;
                                      [Group(0)] private readonly texture_storage_2d<r32float, write> result = null!;
                                      [Group(0)] private readonly texture_multisampled_2d<u32> samples = null!;
                                      [Group(0)] private readonly texture_storage_2d_array<rgba16float, write> layers = null!;

                                      [ComputeShader]
                                      [WorkgroupSize(8, 8)]
                                      public void main([Builtin("global_invocation_id")] uvec3 id)
                                      {
                                          var half = textureSampleLevel(sampled, uSampler, vec2(0.5f), 0.0f);
                                          textureStore(result, id.xy, textureLoad(source, id.xy, 0) + half * f32(textureLoad(samples, id.xy, 1u).x));
                                          textureStore(layers, id.xy, id.z, half);
                                      }
                                  }
                                  """;

    [Fact]
    public void Write_only_storage_textures_are_declared_and_bound()
    {
        var run = ShaderHarness.Run("WebGpuSharp", Shader);
        var shader = System.Activator.CreateInstance(run.Load().GetType("Engine.Client.Renderer.Wgsl.StorageTextureProbeShader")!)!;
        var wgsl = (string)shader.GetType().GetProperty("ShaderSource")!.GetValue(shader)!;

        Assert.Contains("var result: texture_storage_2d<r32float, write>;", wgsl);
        var generated = run.Generated(ShaderFile);
        Assert.Contains("StorageTextureAccess.WriteOnly, Format = global::WebGpuSharp.TextureFormat.R32Float", generated);
        Assert.Contains("TextureView resultView", generated);
        Assert.Contains("var layers: texture_storage_2d_array<rgba16float, write>;", wgsl);
        Assert.Matches(@"TextureFormat\.RGBA16Float, ViewDimension = global::WebGpuSharp\.TextureViewDimension\.D2Array", generated);
    }

    [Fact]
    public void Multisampled_textures_are_bound_as_such()
    {
        var generated = ShaderHarness.Run("WebGpuSharp", Shader).Generated(ShaderFile);
        Assert.Contains("bool samplesMultisampled = true", generated);
        Assert.Contains("bool sourceMultisampled = false", generated);
    }

    [Fact]
    public void Float_textures_without_a_sampler_are_bound_unfilterable()
    {
        var run = ShaderHarness.Run("WebGpuSharp", Shader);
        run.AssertClean();
        var generated = run.Generated(ShaderFile);
        Assert.Matches(@"Binding = 0,[^}]*TextureSampleType\.UnfilterableFloat", generated);
        Assert.Matches(@"Binding = 1,[^}]*TextureSampleType\.Float\b", generated);
    }
}
