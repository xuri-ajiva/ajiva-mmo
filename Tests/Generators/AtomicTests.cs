using Xunit;

namespace Tests.Generators;

public sealed class AtomicTests
{
    private const string Shader = """
                                  using Engine.Generators;
                                  using GlmSharp;

                                  namespace Engine.Client.Renderer.Wgsl;

                                  using static BuiltIn;

                                  [GenerateShader]
                                  public partial class AtomicProbeShader
                                  {
                                      public partial struct Counters(atomic<u32>[] items);

                                      [Group(0), BindingMode(BindingType.Storage)]
                                      private Counters counters;

                                      [ComputeShader]
                                      [WorkgroupSize(64)]
                                      public void main([Builtin("global_invocation_id")] uvec3 id)
                                      {
                                          var slot = atomicAdd(ref counters.Items[0], 1u);
                                          atomicMax(ref counters.Items[id.x + 1u], slot);
                                      }
                                  }
                                  """;

    [Fact]
    public void Ref_arguments_become_pointers_to_atomic_elements()
    {
        var run = ShaderHarness.Run("WebGpuSharp", Shader);
        var shader = System.Activator.CreateInstance(run.Load().GetType("Engine.Client.Renderer.Wgsl.AtomicProbeShader")!)!;
        var wgsl = (string)shader.GetType().GetProperty("ShaderSource")!.GetValue(shader)!;

        Assert.Contains("Items: array<atomic<u32>>", wgsl);
        Assert.Contains("let slot = atomicAdd(&counters.Items[0], 1u);", wgsl);
        Assert.Contains("atomicMax(&counters.Items[id.x + 1u], slot);", wgsl);
    }
}
