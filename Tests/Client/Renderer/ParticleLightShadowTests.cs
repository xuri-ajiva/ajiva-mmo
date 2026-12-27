using System.Runtime.CompilerServices;
using Engine.Client.Renderer.Particles;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using GlmSharp;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class ParticleLightShadowTests
{
    [Fact]
    public async Task Particle_lights_take_the_shadows_of_the_emitter_they_are_close_to()
    {
        const u32 others = 3; // Lights in front of those of particles, which must stay as they are.
        LightData[] sources =
        [
            Source(new vec3(0, 0, 0), map: 2, index: 5, brightness: 1),
            Source(new vec3(6, 0, 0), map: 1, index: 7, brightness: 0.5f),
        ];
        var resolved = new LightData[ParticlePipeline.MaxParticleLights];
        resolved[0] = Light(new vec3(1, 0, 0), radius: 4); // Near the first.
        resolved[1] = Light(new vec3(5, 0, 0), radius: 4); // Near the second, which is still coming on.
        resolved[2] = Light(new vec3(0, 50, 0), radius: 4); // Near none.
        resolved[3] = Light(new vec3(0, 3, 0), radius: 9); // Would reach past the map.

        var lights = await PlaceAsync(resolved, sources, others);

        Assert.All(lights[..(i32)others], light => Assert.Equal(default, light));
        var placed = lights[(i32)others..];
        Assert.Equal((2u, 5u, 4f, 1f), Shadow(placed[0]));
        Assert.Equal((1u, 7u, 4f, 0.5f), Shadow(placed[1]));
        Assert.Equal((0u, 0u, 4f, 1f), Shadow(placed[2]));
        Assert.Equal((2u, 5u, 5f, 1f), Shadow(placed[3]));
        Assert.Equal(new vec3(6, 0, 0), placed[1].ShadowOrigin);
        Assert.Equal(new vec3(5, 0, 0), placed[1].Position);
        Assert.All(placed[4..], light => Assert.Equal(0, light.Radius));

        static (u32, u32, f32, f32) Shadow(LightData light) => (light.ShadowMap, light.ShadowIndex, light.Radius, light.Color.x);
    }

    [Fact]
    public async Task Without_emitters_particle_lights_have_no_shadows()
    {
        var resolved = new LightData[ParticlePipeline.MaxParticleLights];
        resolved[63] = Light(new vec3(1, 2, 3), radius: 4);
        Assert.Equal(resolved, await PlaceAsync(resolved, [], 0));
    }

    private static LightData Light(vec3 position, f32 radius) =>
        new() { Position = position, Type = 1, Color = new vec3(1), Radius = radius };

    private static LightData Source(vec3 position, u32 map, u32 index, f32 brightness) => new()
    {
        Position = position, Color = new vec3(brightness), Radius = 8,
        ShadowOrigin = position, ShadowReach = 8, ShadowMap = map, ShadowIndex = index, ShadowStrength = 1,
    };

    private static async Task<LightData[]> PlaceAsync(LightData[] resolved, LightData[] sources, u32 others)
    {
        await using var gpu = await TestGpu.StartAsync();
        var device = gpu.Device;
        var shader = new ParticleLightShadowShader();
        var size = (u64)Unsafe.SizeOf<LightData>();
        device.PushErrorScope(ErrorFilter.Validation);
        using var layout = shader.CreateBindGroupLayout0(device);
        using var pipelineLayout = shader.CreatePipelineLayout(device, layout);
        using var module = shader.CreateShaderModule(device);
        using var pipeline = device.CreateComputePipelineSync(new ComputePipelineDescriptor
        {
            Layout = pipelineLayout, Compute = new ComputeState { Module = module, EntryPoint = shader.ComputeEntryPoint },
        });
        using var uniformBuffer = device.CreateBuffer(new BufferDescriptor
            { Usage = BufferUsage.Uniform | BufferUsage.CopyDst, Size = (u64)Unsafe.SizeOf<ParticleLightShadowUniforms>() });
        using var resolvedBuffer = device.CreateBuffer(new BufferDescriptor
            { Usage = BufferUsage.Storage | BufferUsage.CopyDst, Size = (u64)resolved.Length * size });
        using var sourceBuffer = device.CreateBuffer(new BufferDescriptor
            { Usage = BufferUsage.Storage | BufferUsage.CopyDst, Size = (u64)Math.Max(sources.Length, 1) * size });
        using var lightBuffer = device.CreateBuffer(new BufferDescriptor
            { Usage = BufferUsage.Storage | BufferUsage.CopySrc, Size = (others + (u64)resolved.Length) * size });
        var uniforms = new ParticleLightShadowUniforms(others, (u32)sources.Length, 0, 0);
        gpu.Queue.WriteBuffer(uniformBuffer, 0, new ReadOnlySpan<ParticleLightShadowUniforms>(ref uniforms));
        gpu.Queue.WriteBuffer(resolvedBuffer, 0, (ReadOnlySpan<LightData>)resolved);
        if (sources.Length > 0) gpu.Queue.WriteBuffer(sourceBuffer, 0, (ReadOnlySpan<LightData>)sources);
        using var group = shader.CreateBindGroup0(device, layout, uniformBuffer, resolvedBuffer, sourceBuffer, lightBuffer);
        using (var commands = device.CreateCommandEncoder())
        {
            using (var pass = commands.BeginComputePass(new ComputePassDescriptor()))
            {
                pass.SetPipeline(pipeline);
                pass.SetBindGroup(0, group);
                pass.DispatchWorkgroups(1, 1, 1);
            }

            commands.FinishAndSubmit(gpu.Queue);
        }

        var (error, message) = await device.PopErrorScopeAsync().WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(error == ErrorType.NoError, message);
        return await gpu.ReadAsync<LightData>(lightBuffer);
    }
}
