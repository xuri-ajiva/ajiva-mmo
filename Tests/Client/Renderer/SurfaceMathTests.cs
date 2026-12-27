using Engine.Client.WebGpu;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.Renderer;

/// <summary>
/// One pixel whose light is no number is enough to turn the screen black: indirect light and reflections take their
/// light from the last frame, so it spreads.
/// </summary>
public sealed class SurfaceMathTests
{
    [Fact]
    public async Task Light_and_patterns_are_finite_for_all_directions_and_pixel_sizes()
    {
        string[] functions =
        [
            "KnitCover", "Shade", "ShadeLamp", "Retroreflect",
            "Mandelbrot color", "Asphalt color", "Gravel color", "Litter color", "Meadow color", "Bark color",
            "Mandelbrot shape", "Asphalt shape", "Gravel shape", "Litter shape", "Meadow shape", "Bark shape",
            "No number", "Triangle seen from its side", "StorableLight",
        ];
        await using var gpu = await TestGpu.StartAsync();
        var device = gpu.Device;
        device.PushErrorScope(ErrorFilter.Validation);
        ISurfaceMathShader shader = new SurfaceMathShader();
        using var result = device.CreateBuffer(new BufferDescriptor
        {
            Size = (ulong)functions.Length * sizeof(uint), Usage = BufferUsage.Storage | BufferUsage.CopySrc,
        });
        using var layout = shader.CreateBindGroupLayout0(device);
        using var pipelineLayout = shader.CreatePipelineLayout(device, layout);
        using var module = shader.CreateShaderModule(device);
        using var pipeline = device.CreateComputePipelineSync(new ComputePipelineDescriptor
        {
            Layout = pipelineLayout,
            Compute = new ComputeState { Module = module, EntryPoint = shader.ComputeEntryPoint },
        });
        using var group = shader.CreateBindGroup0(device, layout, result);
        using (var commands = device.CreateCommandEncoder())
        {
            using (var pass = commands.BeginComputePass(new ComputePassDescriptor()))
            {
                pass.SetPipeline(pipeline);
                pass.SetBindGroup(0, group);
                pass.DispatchWorkgroups(1024, 64, 1);
            }

            commands.FinishAndSubmit(gpu.Queue);
        }

        var (error, message) = await device.PopErrorScopeAsync().WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(error == ErrorType.NoError, message);
        var broken = await gpu.ReadAsync<uint>(result);

        Assert.Equal(["No number"], functions.Where((_, i) => broken[i] != 0));
    }
}
