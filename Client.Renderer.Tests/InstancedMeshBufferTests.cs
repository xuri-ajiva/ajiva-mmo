using System.Runtime.CompilerServices;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Resources;
using Client.WebGpu;
using Client.Wgsl;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WebGpuSharp;
using Xunit;

namespace Client.Renderer.Tests;

public sealed class InstancedMeshBufferTests
{
    [Fact]
    public async Task InstanceUploadsGrowBuffersByElementCount()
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

        var loader = host.Services.GetRequiredService<ResourceManager>();
        var retireQueue = host.Services.GetRequiredService<GpuRetireQueue>();
        try
        {
            const int count = 53_248;
            var instances = new PbrGBufferShader.Instance[count];
            var queue = loader.Gpu.Queue;
            using var simple = new SimpleInstancedMeshBBuffer<uint, PbrGBufferShader.Instance>(
                CreateMesh(loader), CreateInstanceBuffer(loader), instances);
            using var advanced = new AdvancedInstancedMeshBuffer<uint, PbrGBufferShader.Instance,
                PbrGBufferShader.PbrMaterialUniform>(CreateMesh(loader), default,
                loader.CreateBuffer<PbrGBufferShader.PbrMaterialUniform>(BufferUsage.Uniform | BufferUsage.CopyDst, 1),
                CreateInstanceBuffer(loader), instances);

            simple.CreateAndWriteBuffers(queue, loader);
            advanced.CreateAndWriteBuffers(queue, loader);
            await queue.OnSubmittedWorkDoneAsync().WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

            var expectedBytes = (ulong)count * (ulong)Unsafe.SizeOf<PbrGBufferShader.Instance>();
            Assert.Equal((ulong)count, simple.InstanceBuffer.Count);
            Assert.Equal((ulong)count, advanced.InstanceBuffer.Count);
            Assert.Equal(expectedBytes, simple.InstanceBuffer.Buffer.GetSize());
            Assert.Equal(expectedBytes, advanced.InstanceBuffer.Buffer.GetSize());
            Assert.False(loader.Gpu.IsLost);
        }
        finally
        {
            retireQueue.Flush();
            await gpuHost.StoppedAsync(CancellationToken.None);
        }
    }

    private static AjivaMesh<uint> CreateMesh(ResourceManager loader) =>
        new(loader.CreateMesh<uint>("test mesh", [0, 0, 0, 0], [0, 1, 2, 0]));

    private static AjivaBuffer<PbrGBufferShader.Instance> CreateInstanceBuffer(ResourceManager loader) =>
        loader.CreateBuffer<PbrGBufferShader.Instance>(BufferUsage.Vertex | BufferUsage.CopyDst, 1);
}
