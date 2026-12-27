using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Microsoft.Extensions.Logging.Abstractions;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.Renderer;

/// <summary>
/// Compiles the generated WGSL of every renderer shader with Dawn's WGSL front end (Tint), which is stricter than the
/// generator's own checks, so translation mistakes show up here instead of as GPU errors at runtime. Uses the same
/// <see cref="ShaderValidator"/> as hot reload and the editor.
/// </summary>
public sealed class ShaderCompilationTests(ShaderCompilationTests.SharedGpu gpu) : IClassFixture<ShaderCompilationTests.SharedGpu>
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

        var result = await new ShaderValidator(gpu.DeviceOrSkip()).ValidateAsync(shader, cancellationToken);

        Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Describe()));
    }

    [Fact]
    public async Task BrokenWgsl_IsRejectedWithLineAndColumn()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        const string wgsl = """
                            @fragment
                            fn fs_main() -> @location(0) vec4<f32> {
                                return vec4<f32>(undefinedValue, 0.0, 0.0, 1.0);
                            }
                            """;

        var result = await new ShaderValidator(gpu.DeviceOrSkip())
            .ValidateAsync("Broken", wgsl, [10, 11, 12, 13], "Broken.wgsl.cs", cancellationToken);

        Assert.False(result.IsValid);
        Assert.NotNull(result.Error);
        var error = Assert.Single(result.Messages, message => message.Type == CompilationMessageType.Error);
        Assert.Contains("undefinedValue", error.Text);
        Assert.Equal(3ul, error.Line);
        Assert.Equal(22ul, error.Column);
        Assert.Equal(12, error.SourceLine);
        Assert.Contains(result.Describe(), line => line.StartsWith("Broken.wgsl.cs(12): error: "));
    }

    /// <summary>One device for all cases: creating it takes longer than compiling a shader.</summary>
    public sealed class SharedGpu : IAsyncLifetime
    {
        private GpuContext? _context;
        private string _unavailable = "";

        public async ValueTask InitializeAsync()
        {
            try
            {
                _context = await GpuContext.CreateAsync(new GpuOptions { BreakOnGpuError = false },
                    NullLogger<GpuContext>.Instance, cancellationToken: TestContext.Current.CancellationToken);
            }
            catch (GpuUnavailableException exception)
            {
                _unavailable = exception.Message;
            }
        }

        public Device DeviceOrSkip()
        {
            Assert.SkipWhen(_context is null, $"No Dawn adapter: {_unavailable}");
            return _context!.Device;
        }

        public ValueTask DisposeAsync()
        {
            _context?.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
