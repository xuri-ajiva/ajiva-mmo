using Client.WebGpu;
using Client.Wgsl;
using Microsoft.Extensions.Logging.Abstractions;
using WebGpuSharp;
using Xunit;

namespace Client.Renderer.Tests;

/// <summary>
/// Compiles the generated WGSL of every renderer shader with Dawn's WGSL front end (Tint), which is stricter than the
/// generator's own checks, so translation mistakes show up here instead of as GPU errors at runtime.
/// </summary>
public sealed class ShaderCompilationTests
{
    public static TheoryData<string> ShaderTypes() =>
    [
        .. typeof(IWgslShader).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(IWgslShader).IsAssignableFrom(type))
            .Select(type => type.FullName!)
    ];

    [Fact]
    public void EveryRendererShaderIsListed() => Assert.NotEmpty(ShaderTypes());

    [Theory]
    [MemberData(nameof(ShaderTypes))]
    public async Task GeneratedWgsl_CompilesWithDawn(string shaderTypeName)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var shader = (IWgslShader)Activator.CreateInstance(typeof(IWgslShader).Assembly.GetType(shaderTypeName)!)!;

        GpuContext context;
        try
        {
            context = await GpuContext.CreateAsync(new GpuOptions { BreakOnGpuError = false },
                NullLogger<GpuContext>.Instance, cancellationToken: cancellationToken);
        }
        catch (GpuUnavailableException exception)
        {
            Assert.Skip($"No Dawn adapter: {exception.Message}");
            return;
        }

        using (context)
        {
            var device = context.Device;
            device.PushErrorScope(ErrorFilter.Validation);
            using (device.CreateShaderModuleWGSL(shaderTypeName,
                       new ShaderModuleWGSLDescriptor { Code = shader.ShaderSource }))
            {
            }

            var (errorType, message) = await device.PopErrorScopeAsync()
                .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            Assert.True(errorType == ErrorType.NoError, $"{shaderTypeName}: {message}");
        }
    }
}
