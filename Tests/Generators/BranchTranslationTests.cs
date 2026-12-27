using Xunit;

namespace Tests.Generators;

public sealed class BranchTranslationTests
{
    private const string Shader = """
                                  using Engine.Generators;
                                  using GlmSharp;

                                  namespace Engine.Client.Renderer.Wgsl;

                                  using static BuiltIn;

                                  [GenerateShader]
                                  public partial class BranchProbeShader
                                  {
                                      public partial struct Varyings([Builtin("position")] vec4 position);

                                      [VertexShader]
                                      public Varyings vs_main([Builtin("vertex_index")] u32 vertexIndex)
                                      {
                                          var uv = vec2f(f32((vertexIndex << 1) & 2u), f32(vertexIndex & 2u));
                                          return new Varyings(vec4f(uv * 2.0f - 1.0f, 0.0f, 1.0f));
                                      }

                                      private f32 Pick(f32 x)
                                      {
                                          return x > 0.5f ? 1.0f : 0.0f;
                                      }

                                      [FragmentShader]
                                      public vec4 fs_main(Varyings v)
                                      {
                                          var x = v.Position.x;
                                          f32 shade;
                                          if (x < 1.0f)
                                          {
                                              shade = 0.25f;
                                          }
                                          else if (x < 2.0f)
                                          {
                                              shade = 0.5f;
                                          }
                                          else
                                          {
                                              shade = 1.0f;
                                          }

                                          var picked = x > 3.0f ? shade : Pick(x);
                                          return vec4f(picked, picked, picked, 1.0f);
                                      }
                                  }
                                  """;

    private static string Wgsl()
    {
        var assembly = ShaderHarness.Run("WebGpuSharp", Shader).Load();
        var shader = System.Activator.CreateInstance(assembly.GetType("Engine.Client.Renderer.Wgsl.BranchProbeShader")!)!;
        return (string)shader.GetType().GetProperty("ShaderSource")!.GetValue(shader)!;
    }

    [Fact]
    public void ElseIf_NestsTheIfInTheElseBlock()
    {
        Assert.Matches(@"else\s*\{\s*if \(x < 2\.0", Wgsl());
    }

    [Fact]
    public void Conditional_BecomesSelect()
    {
        Assert.Matches(@"select\(Pick\(x\), shade, x > 3\.0", Wgsl());
    }

    [Fact]
    public void ReturnedConditional_BecomesIfElse()
    {
        Assert.Matches(@"if \(x > 0\.5f?\) \{ return 1\.0", Wgsl());
    }
}
