using Client.Wgsl;
using Xunit;

namespace Client.Renderer.Tests;

public sealed class ShaderValidationTests
{
    [Fact]
    public async Task Dawn_accepts_every_compiled_shader()
    {
        await using var gpu = await TestGpu.StartAsync();
        var validator = new ShaderValidator(gpu.Device);
        foreach (var shader in new CompiledShaderManager().Shaders)
        {
            var result = await validator.ValidateAsync(shader, TestContext.Current.CancellationToken);
            Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Describe()));
        }
    }
}
