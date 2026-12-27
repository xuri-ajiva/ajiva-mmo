using System;
using System.Linq;
using Xunit;

namespace Tests.Generators;

public sealed class BufferLayoutAndVisibilityTests
{
    [Fact]
    public void Unpadded_uniform_vec3_after_scalar_reports_WGSL032()
    {
        const string source = """
                              using Engine.Generators;
                              using GlmSharp;

                              namespace Engine.Client.Renderer.Wgsl;

                              using static BuiltIn;

                              [GenerateShader]
                              public partial class BadUniformShader
                              {
                                  public partial struct BadUniforms(
                                      f32 a,
                                      vec3 b
                                  );

                                  [Group(0), BindingMode(BindingType.Uniform)]
                                  private BadUniforms ub;

                                  [ComputeShader]
                                  [WorkgroupSize(1)]
                                  public void main()
                                  {
                                      var x = ub.A + ub.B.x;
                                  }
                              }
                              """;

        var run = ShaderHarness.Run("WebGpuSharp", source);
        var diag = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "WGSL032");
        Assert.Contains("b", diag.GetMessage());
        Assert.Contains("4", diag.GetMessage());
        Assert.Contains("16", diag.GetMessage());
    }

    [Fact]
    public void Mat3_in_uniform_struct_reports_WGSL033()
    {
        const string source = """
                              using Engine.Generators;
                              using GlmSharp;

                              namespace Engine.Client.Renderer.Wgsl;

                              [GenerateShader]
                              public partial class Mat3UniformShader
                              {
                                  public partial struct Mat3Uniforms(
                                      mat3 basis
                                  );

                                  [Group(0), BindingMode(BindingType.Uniform)]
                                  private Mat3Uniforms ub;

                                  [ComputeShader]
                                  [WorkgroupSize(1)]
                                  public void main()
                                  {
                                      var m = ub.Basis;
                                  }
                              }
                              """;

        var run = ShaderHarness.Run("WebGpuSharp", source);
        Assert.Contains(run.GeneratorDiagnostics, d => d.Id == "WGSL033");
    }

    [Fact]
    public void Missing_trailing_padding_on_uniform_struct_reports_WGSL034()
    {
        const string source = """
                              using Engine.Generators;
                              using GlmSharp;

                              namespace Engine.Client.Renderer.Wgsl;

                              [GenerateShader]
                              public partial class TrailingPadShader
                              {
                                  public partial struct UnpaddedTail(
                                      vec4 color,
                                      f32 intensity
                                  );

                                  [Group(0), BindingMode(BindingType.Uniform)]
                                  private UnpaddedTail ub;

                                  [ComputeShader]
                                  [WorkgroupSize(1)]
                                  public void main()
                                  {
                                      var x = ub.Color.x * ub.Intensity;
                                  }
                              }
                              """;

        var run = ShaderHarness.Run("WebGpuSharp", source);
        var diag = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "WGSL034");
        Assert.Contains("20", diag.GetMessage());
        Assert.Contains("32", diag.GetMessage());
    }

    [Fact]
    public void Properly_padded_uniform_and_unpadded_local_helper_struct_report_no_warnings()
    {
        const string source = """
                              using Engine.Generators;
                              using GlmSharp;

                              namespace Engine.Client.Renderer.Wgsl;

                              [GenerateShader]
                              public partial class CleanPaddingShader
                              {
                                  public partial struct GoodUniforms(
                                      vec3 position,
                                      f32 radius,
                                      vec2 uvScale,
                                      f32 pad0,
                                      f32 pad1
                                  );

                                  public partial struct LocalOnly(
                                      f32 a,
                                      vec3 b
                                  );

                                  [Group(0), BindingMode(BindingType.Uniform)]
                                  private GoodUniforms ub;

                                  [ComputeShader]
                                  [WorkgroupSize(1)]
                                  public void main()
                                  {
                                      var local = new LocalOnly(ub.Radius, ub.Position);
                                  }
                              }
                              """;

        var run = ShaderHarness.Run("WebGpuSharp", source);
        run.AssertClean();
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Id is "WGSL032" or "WGSL033" or "WGSL034");
    }

    [Fact]
    public void Per_stage_visibility_tracks_entry_points_and_helper_calls()
    {
        const string source = """
                              using Engine.Generators;
                              using GlmSharp;

                              namespace Engine.Client.Renderer.Wgsl;

                              using static BuiltIn;

                              [GenerateShader]
                              public partial class StageVisibilityShader
                              {
                                  public partial struct Varyings(
                                      [Builtin("position")] vec4 position,
                                      [Location(0)] vec2 uv
                                  );

                                  public partial struct VertexUniforms(mat4 mvp);
                                  public partial struct SharedUniforms(vec4 tint);

                                  [Group(0), BindingMode(BindingType.Uniform)]
                                  private VertexUniforms ubVertex;

                                  [Group(0), BindingMode(BindingType.Uniform)]
                                  private SharedUniforms ubShared;

                                  [Group(0)] private readonly texture_2d<f32> uTex = null!;
                                  [Group(0), BindingMode(BindingType.Filtering)] private readonly sampler uSampler = null!;

                                  private vec4 SampleHelper(vec2 uv)
                                  {
                                      return textureSample(uTex, uSampler, uv) * ubShared.Tint;
                                  }

                                  [VertexShader]
                                  public Varyings vs_main([Builtin("vertex_index")] u32 i)
                                  {
                                      var p = ubVertex.Mvp * vec4(ubShared.Tint.x, 0.0f, 0.0f, 1.0f);
                                      return new Varyings(p, vec2(0.0f, 0.0f));
                                  }

                                  [FragmentShader]
                                  public vec4 fs_main(Varyings v)
                                  {
                                      return SampleHelper(v.Uv);
                                  }
                              }
                              """;

        var run = ShaderHarness.Run("WebGpuSharp", source);
        run.AssertClean();
        var generated = run.Generated("StageVisibilityShader.g.cs");
        var layoutSection = generated[..generated.IndexOf("CreateBindGroup0", StringComparison.Ordinal)];
        var entries = layoutSection.Split(["new global::WebGpuSharp.BindGroupLayoutEntry"], StringSplitOptions.None)
            .Skip(1)
            .ToArray();

        var vertexOnly = entries.Single(e => e.Contains("Binding = 0,"));
        Assert.Contains("ShaderStage.Vertex | extraVisibility", vertexOnly);
        Assert.DoesNotContain("ShaderStage.Fragment", vertexOnly);

        var shared = entries.Single(e => e.Contains("Binding = 1,"));
        Assert.Contains("ShaderStage.Vertex | global::WebGpuSharp.ShaderStage.Fragment | extraVisibility", shared);
        Assert.DoesNotContain("ShaderStage.Compute", shared);

        var fragTex = entries.Single(e => e.Contains("Binding = 2,"));
        Assert.Contains("ShaderStage.Fragment | extraVisibility", fragTex);
        Assert.DoesNotContain("ShaderStage.Vertex", fragTex);

        var fragSampler = entries.Single(e => e.Contains("Binding = 3,"));
        Assert.Contains("ShaderStage.Fragment | extraVisibility", fragSampler);
        Assert.DoesNotContain("ShaderStage.Vertex", fragSampler);
    }
}
