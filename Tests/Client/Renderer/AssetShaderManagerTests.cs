using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Assets;
using Xunit;
using Decision = Engine.Client.Renderer.Wgsl.AssetShaderManager.Decision;

namespace Tests.Client.Renderer;

/// <summary>Which published shaders a client takes. Swapping in and Dawn validation need a running client.</summary>
public sealed class AssetShaderManagerTests
{
    private static readonly IWgslShader Gizmo = new GizmoShader();

    private static ShaderData Published(string wgsl, ulong? hash = null) =>
        new(nameof(GizmoShader), hash ?? Gizmo.InterfaceHash, wgsl);

    [Fact]
    public void New_text_with_the_same_interface_is_validated()
    {
        Assert.Equal(Decision.Validate, AssetShaderManager.Decide(Gizmo, null, Published(Gizmo.ShaderSource + "\n// edited")));
    }

    [Fact]
    public void Text_from_different_csharp_is_refused()
    {
        Assert.Equal(Decision.InterfaceMismatch,
            AssetShaderManager.Decide(Gizmo, null, Published(Gizmo.ShaderSource + "\n// edited", Gizmo.InterfaceHash + 1)));
    }

    [Fact]
    public void The_compiled_text_drops_a_replacement_and_the_text_in_use_is_kept()
    {
        var edited = Gizmo.ShaderSource + "\n// edited";
        Assert.Equal(Decision.UseCompiled, AssetShaderManager.Decide(Gizmo, Gizmo.WithSource(edited), Published(Gizmo.ShaderSource)));
        Assert.Equal(Decision.Keep, AssetShaderManager.Decide(Gizmo, Gizmo.WithSource(edited), Published(edited)));
    }

    [Fact]
    public void Every_compiled_shader_takes_other_text_as_a_new_instance_of_its_own_type()
    {
        foreach (var shader in new CompiledShaderManager().Shaders)
        {
            var replaced = shader.WithSource("// other");
            Assert.IsType(shader.GetType(), replaced);
            Assert.NotSame(shader, replaced);
            Assert.Equal("// other", replaced.ShaderSource);
            Assert.True(replaced.ShaderSourceMap.IsEmpty);
            Assert.Equal(shader.InterfaceHash, replaced.InterfaceHash);
        }
    }
}
