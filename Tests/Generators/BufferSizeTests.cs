using Xunit;

namespace Tests.Generators;

public sealed class BufferSizeTests
{
    private const string Shader = """
                                  using Engine.Generators;
                                  using GlmSharp;

                                  namespace Engine.Client.Renderer.Wgsl;

                                  using static BuiltIn;

                                  [GenerateShader]
                                  public partial class BufferProbeShader
                                  {
                                      public partial struct Settings(vec4 value);

                                      public partial struct Items(u32[] values);

                                      [Group(0), BindingMode(BindingType.Uniform)]
                                      private Settings settings;

                                      [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
                                      private Items items;

                                      [ComputeShader]
                                      public void cs_main([Builtin("global_invocation_id")] uvec3 id)
                                      {
                                          var value = items.Values[id.x];
                                      }
                                  }
                                  """;

    [Fact]
    public void Runtime_sized_buffers_bind_whole_and_need_no_minimum()
    {
        var run = ShaderHarness.Run("WebGpuSharp", Shader);
        run.AssertClean();
        var generated = run.Generated("BufferProbeShader.g.cs");

        Assert.Contains("itemsMinSize ?? 0", generated);
        Assert.Matches(@"itemsSize \?\? \S*WHOLE_SIZE", generated);
        Assert.Contains("settingsMinSize ?? (ulong)Marshal.SizeOf<Settings>()", generated);
        Assert.Contains("settingsSize ?? (ulong)Marshal.SizeOf<Settings>()", generated);
    }
}
