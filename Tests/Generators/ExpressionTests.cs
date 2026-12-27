using Xunit;

namespace Tests.Generators;

public sealed class ExpressionTests
{
    private const string Shader = """
                                  using Engine.Generators;
                                  using GlmSharp;

                                  namespace Engine.Client.Renderer.Wgsl;

                                  using static BuiltIn;

                                  [GenerateShader]
                                  public partial class ExpressionProbeShader
                                  {
                                      public partial struct Values(u32[] items);
                                      public partial struct Pair(u32 first, u32 second);

                                      [Group(0), BindingMode(BindingType.Storage)]
                                      private Values values;

                                      [ComputeShader]
                                      [WorkgroupSize(1)]
                                      public void main([Builtin("global_invocation_id")] uvec3 id)
                                      {
                                          values.Items[0] = 1u << (i32)(id.x & 31u);
                                          values.Items[1] = id.x >> 8;
                                          var pair = vec2u(0u, 0u);
                                          pair[1] = id.y;
                                          values.Items[2] = pair.y;
                                          var one = new Pair(1u, 2u);
                                          one.First = 3u;
                                          values.Items[3] = bitcast<u32>(1.0f);
                                      }
                                  }
                                  """;

    private static readonly string Wgsl = Compile();

    [Fact]
    public void Shift_amounts_lose_the_cast_to_int_that_only_csharp_needs()
    {
        Assert.Contains("values.Items[0] = 1u << (id.x & 31u);", Wgsl);
        Assert.Contains("values.Items[1] = id.x >> 8;", Wgsl);
    }

    [Fact]
    public void Bitcast_keeps_its_target_type() => Assert.Contains("values.Items[3] = bitcast<u32>(1.0f);", Wgsl);

    [Fact]
    public void Parameters_by_reference_are_an_error()
    {
        var run = ShaderHarness.Run("WebGpuSharp", Shader.Replace("[ComputeShader]", """
            private static void Next(ref u32 state) { state = state + 1u; }

            [ComputeShader]
            """));
        Assert.Contains(run.GeneratorDiagnostics, diagnostic => diagnostic.Id == "WGSL035");
    }

    [Fact]
    public void What_is_assigned_in_parts_is_a_variable()
    {
        Assert.Contains("var pair = vec2u(0u, 0u);", Wgsl);
        Assert.Contains("var one = Pair(1u, 2u);", Wgsl);
    }

    private static string Compile()
    {
        var run = ShaderHarness.Run("WebGpuSharp", Shader);
        var shader = System.Activator.CreateInstance(run.Load().GetType("Engine.Client.Renderer.Wgsl.ExpressionProbeShader")!)!;
        return (string)shader.GetType().GetProperty("ShaderSource")!.GetValue(shader)!;
    }
}
