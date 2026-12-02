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
        Assert.IsType<WboitAccumShader>(_shaders.GetCurrentShader<IWboitAccumShader>());
    }

    [Fact]
    public void ReturnsTheSameInstanceEachTime() =>
        Assert.Same(_shaders.GetCurrentShader<IPbrGBufferShader>(), _shaders.GetCurrentShader<IPbrGBufferShader>());

    [Fact]
    public void ThrowsForAShaderItDoesNotHave() =>
        Assert.Throws<InvalidOperationException>(() => _shaders.GetCurrentShader<IUnknownShader>());

    public interface IUnknownShader : IWgslShader;
}
