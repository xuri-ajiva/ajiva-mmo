using Client.Wgsl;
using Xunit;

namespace Client.Renderer.Tests;

public sealed class CompiledShaderManagerTests
{
    private readonly CompiledShaderManager _shaders = new();

    [Fact]
    public void ServesEveryRendererShaderInterface()
    {
        Assert.IsType<CompositorShader>(_shaders.GetCurrentShader<ICompositorShader>());
        Assert.IsType<GizmoShader>(_shaders.GetCurrentShader<IGizmoShader>());
        Assert.IsType<ImGuiShader>(_shaders.GetCurrentShader<IImGuiShader>());
        Assert.IsType<ObjectSamplingShader>(_shaders.GetCurrentShader<IObjectSamplingShader>());
        Assert.IsType<PbrDeferredLightingShader>(_shaders.GetCurrentShader<IPbrDeferredLightingShader>());
        Assert.IsType<PbrGBufferShader>(_shaders.GetCurrentShader<IPbrGBufferShader>());
        Assert.IsType<RmlShader>(_shaders.GetCurrentShader<IRmlShader>());
        Assert.IsType<PbrForwardShader>(_shaders.GetCurrentShader<IPbrForwardShader>());
    }

    [Fact]
    public void ReturnsTheSameInstanceEachTime() =>
        Assert.Same(_shaders.GetCurrentShader<IPbrGBufferShader>(), _shaders.GetCurrentShader<IPbrGBufferShader>());

    [Fact]
    public void ThrowsForAShaderItDoesNotHave() =>
        Assert.Throws<InvalidOperationException>(() => _shaders.GetCurrentShader<IUnknownShader>());

    [Fact]
    public void Forward_plus_and_the_visibility_buffer_shade_shadows_alike()
    {
        Assert.Equal(Shadows(_shaders.GetCurrentShader<IPbrForwardShader>()),
            Shadows(_shaders.GetCurrentShader<IPbrMaterialShader>()));

        static string Shadows(IWgslShader shader)
        {
            var source = shader.ShaderSource;
            var start = source.IndexOf("fn SampleCascade(", StringComparison.Ordinal);
            var last = source.IndexOf("fn SunShadow(", start, StringComparison.Ordinal);
            return source[start..source.IndexOf("\n}", last, StringComparison.Ordinal)];
        }
    }

    [Fact]
    public void Fog_is_the_same_before_opaque_and_transparent_surfaces()
    {
        Assert.Equal(Fog(_shaders.GetCurrentShader<ISceneMergeShader>()), Fog(_shaders.GetCurrentShader<IPbrForwardShader>()));

        static string Fog(IWgslShader shader)
        {
            var source = shader.ShaderSource;
            var start = source.IndexOf("fn FogUpTo(", StringComparison.Ordinal);
            return source[start..source.IndexOf("\n}", start, StringComparison.Ordinal)];
        }
    }

    public interface IUnknownShader : IWgslShader;
}
