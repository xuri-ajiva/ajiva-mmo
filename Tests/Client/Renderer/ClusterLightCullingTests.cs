using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Client.Renderer.Pipelines;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using GlmSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WebGpuSharp;
using Xunit;
using Buffer = WebGpuSharp.Buffer;

namespace Tests.Client.Renderer;

/// <summary>Runs <see cref="ClusterLightCullingShader"/> on the GPU and checks which clusters each light lands in.</summary>
public sealed class ClusterLightCullingTests
{
    private const float SliceNear = 0.1f, SliceFar = 400f;
    private static readonly uvec3 Counts = ForwardPlusPipeline.ClusterCounts;

    [Fact]
    public async Task Lights_land_in_the_clusters_they_reach()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddLogging();
        builder.Services.AddMetrics();
        builder.Services.AddWebGpu(builder.Configuration, DawnFeatures.ForMultiThreadedDevice);
        builder.Services.AddSingleton<ResourceManager>();
        using var host = builder.Build();
        var gpuHost = host.Services.GetRequiredService<GpuContextHost>();
        try
        {
            await gpuHost.StartingAsync(cancellationToken);
        }
        catch (GpuUnavailableException exception)
        {
            Assert.Skip($"No compatible Dawn adapter: {exception.Message}");
            return;
        }

        try
        {
            // The camera sits at the origin looking down -z.
            LightData[] lights =
            [
                new() { Position = new vec3(0, -1, 0), Type = 0, Color = new vec3(1), Radius = 0 }, // directional: every cluster
                new() { Position = new vec3(0, 0, -10), Type = 1, Color = new vec3(1), Radius = 1 }, // straight ahead, 9 to 11 m away
                new() { Position = new vec3(0, 0, 10), Type = 1, Color = new vec3(1), Radius = 1 }, // behind the camera
                new() { Position = new vec3(1000, 0, -10), Type = 1, Color = new vec3(1), Radius = 1 }, // far off to the side
                .. Enumerable.Repeat(new LightData
                    { Position = new vec3(0, 0, -10), Type = 1, Color = new vec3(1), Radius = 1 }, 3000), // crowded
            ];
            var entries = await CullAsync(host.Services.GetRequiredService<ResourceManager>(), lights, cancellationToken);

            var total = (int)(Counts.x * Counts.y * Counts.z);
            var clustersOf = new List<(uint X, uint Y, uint Slice)>[lights.Length];
            for (var light = 0; light < lights.Length; light++) clustersOf[light] = [];
            for (var cluster = 0u; cluster < total; cluster++)
            {
                var words = (lights.Length + 31) / 32;
                var groups = (words + 31) / 32;
                var start = (int)cluster * (groups + words);
                for (var light = 0; light < lights.Length; light++)
                {
                    // Readers skip words without their bit in the first group of words.
                    if ((entries[start + light / 1024] >> (light / 32 % 32) & 1) == 0 && entries[start + groups + light / 32] != 0)
                        Assert.Fail($"Cluster {cluster} has light {light} in a word that readers skip.");
                    if ((entries[start + groups + light / 32] >> (light % 32) & 1) != 0)
                        clustersOf[light].Add((cluster % Counts.x, cluster / Counts.x % Counts.y, cluster / (Counts.x * Counts.y)));
                }
            }

            Assert.Equal(total, clustersOf[0].Count);
            Assert.Empty(clustersOf[2]);
            Assert.Empty(clustersOf[3]);
            Assert.All(clustersOf[4..], clusters => Assert.Equal(clustersOf[1], clusters));

            // 9 to 11 m lies inside slice 13 (8.9 to 12.6 m). The sphere covers the two middle tiles across and, as
            // tall tiles are narrower in NDC, at most the middle three down.
            var ahead = clustersOf[1];
            Assert.Contains((7u, 4u, 13u), ahead);
            Assert.Contains((8u, 4u, 13u), ahead);
            Assert.All(ahead, cluster =>
            {
                Assert.Equal(13u, cluster.Slice);
                Assert.InRange(cluster.X, 7u, 8u);
                Assert.InRange(cluster.Y, 3u, 5u);
            });
        }
        finally
        {
            host.Services.GetRequiredService<GpuRetireQueue>().Flush();
            await gpuHost.StoppedAsync(CancellationToken.None);
        }
    }

    private static async Task<uint[]> CullAsync(ResourceManager loader, LightData[] lights,
        CancellationToken cancellationToken)
    {
        var device = loader.Gpu.Device;
        var shader = new ClusterLightCullingShader();
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3, 16f / 9, 0.01f, 1000f);
        var uniforms = new ClusterLightCullingShader.CullUniforms
        {
            ViewRef = Matrix4x4.Identity,
            ClusterCounts = Counts,
            LightCount = (uint)lights.Length,
            ProjectionScale = new vec2(projection.M11, projection.M22),
            SliceNear = SliceNear,
            SliceFar = SliceFar,
        };
        var entriesSize = (ulong)(Counts.x * Counts.y * Counts.z * ForwardPlusPipeline.ClusterStride((uint)lights.Length) * sizeof(uint));

        using var uniformBuffer = Upload(MemoryMarshal.AsBytes(new ReadOnlySpan<ClusterLightCullingShader.CullUniforms>(ref uniforms)),
            BufferUsage.Uniform);
        using var lightBuffer = Upload(MemoryMarshal.AsBytes(lights.AsSpan()), BufferUsage.Storage);
        using var entryBuffer = device.CreateBuffer(new BufferDescriptor
            { Label = "cluster entries", Usage = BufferUsage.Storage | BufferUsage.CopySrc, Size = entriesSize });
        using var readBuffer = device.CreateBuffer(new BufferDescriptor
            { Label = "cluster read", Usage = BufferUsage.MapRead | BufferUsage.CopyDst, Size = entriesSize });

        using var layout = shader.CreateBindGroupLayout0(device, lightsBufferMinSize: 0, clusterLightsMinSize: 0);
        using var pipelineLayout = shader.CreatePipelineLayout(device, layout);
        using var module = shader.CreateShaderModule(device);
        using var pipeline = device.CreateComputePipelineSync(new ComputePipelineDescriptor
            { Layout = pipelineLayout, Compute = new ComputeState { Module = module, EntryPoint = shader.ComputeEntryPoint } });
        using var bindGroup = shader.CreateBindGroup0(device, layout, uniformBuffer, lightBuffer, entryBuffer,
            lightsBufferSize: lightBuffer.GetSize(), clusterLightsSize: entriesSize);

        using (var commands = device.CreateCommandEncoder(new CommandEncoderDescriptor()))
        {
            using (var pass = commands.BeginComputePass(new ComputePassDescriptor()))
            {
                pass.SetPipeline(pipeline);
                pass.SetBindGroup(0, bindGroup);
                pass.DispatchWorkgroups((Counts.x * Counts.y * Counts.z + 63) / 64, 1, 1);
            }

            commands.CopyBufferToBuffer(entryBuffer, 0, readBuffer, 0, entriesSize);
            commands.FinishAndSubmit(loader.Gpu.Queue);
        }

        Assert.Equal(MapAsyncStatus.Success, await readBuffer.MapAsync(MapMode.Read).WaitAsync(cancellationToken));
        var entries = new uint[entriesSize / sizeof(uint)];
        try
        {
            readBuffer.GetConstMappedRange<uint>(0, (nuint)entries.Length, mapped => mapped.CopyTo(entries));
        }
        finally
        {
            readBuffer.Unmap();
        }

        return entries;

        Buffer Upload(ReadOnlySpan<byte> bytes, BufferUsage usage)
        {
            var buffer = device.CreateBuffer(new BufferDescriptor
                { Usage = usage | BufferUsage.CopyDst, Size = ((ulong)bytes.Length + 15) / 16 * 16 });
            loader.Gpu.Queue.WriteBuffer(buffer, 0, bytes);
            return buffer;
        }
    }
}
