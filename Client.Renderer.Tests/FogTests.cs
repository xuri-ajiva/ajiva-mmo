using System.Numerics;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Pipelines;
using Client.WebGpu;
using Client.Wgsl;
using WebGpuSharp;
using Xunit;

namespace Client.Renderer.Tests;

public sealed class FogTests
{
    private const uint Depth = 64;

    [Fact]
    public void Rays_lead_to_what_the_camera_shows_there()
    {
        var position = new Vector3(3, 2, -5);
        var camera = new CameraView(position, Matrix4x4.CreateLookAt(position, new Vector3(-4, 1, 8), Vector3.UnitY),
            ReversedProjection.CreatePerspectiveFieldOfView(1.1f, 16f / 9, 0.1f, 500));
        var (forward, right, up) = camera.Rays;

        var clip = Vector4.Transform(position + (forward + right * 0.5f - up * 0.25f) * 40, camera.ViewProjectionMatrix);

        Assert.Equal(40, clip.W, 1e-3f);
        Assert.Equal(0.5f, clip.X / clip.W, 1e-4f);
        Assert.Equal(-0.25f, clip.Y / clip.W, 1e-4f);
    }

    [Fact]
    public async Task Even_fog_dims_by_distance_and_fills_in_its_own_light()
    {
        const float density = 0.05f, distance = 60, light = 3;
        await using var gpu = await TestGpu.StartAsync();
        IFogIntegrateShader shader = new FogIntegrateShader();
        var uniforms = new FogScatterShader.FogUniforms { ForwardRef = Vector3.UnitZ, Distance = distance };
        using var buffer = gpu.Device.CreateBuffer(new BufferDescriptor
        {
            Usage = BufferUsage.Uniform | BufferUsage.CopyDst,
            Size = (ulong)System.Runtime.InteropServices.Marshal.SizeOf<FogScatterShader.FogUniforms>(),
        });
        gpu.Queue.WriteBuffer(buffer, 0, new ReadOnlySpan<FogScatterShader.FogUniforms>(ref uniforms));
        using var cells = CreateGrid(TextureFormat.RGBA32Float, TextureUsage.CopyDst | TextureUsage.TextureBinding);
        using var fog = CreateGrid(TextureFormat.RGBA16Float, TextureUsage.CopySrc | TextureUsage.StorageBinding);
        var values = new Vector4[Depth];
        Array.Fill(values, new Vector4(new Vector3(light * density), density));
        gpu.Queue.WriteTexture(new TexelCopyTextureInfo { Texture = cells }, values,
            new TexelCopyBufferLayout { BytesPerRow = 16, RowsPerImage = 1 }, new Extent3D(1, 1, Depth));

        using var layout = shader.CreateBindGroupLayout0(gpu.Device);
        using var pipelineLayout = shader.CreatePipelineLayout(gpu.Device, layout);
        using var module = shader.CreateShaderModule(gpu.Device);
        using var pipeline = gpu.Device.CreateComputePipelineSync(new ComputePipelineDescriptor
            { Layout = pipelineLayout, Compute = new ComputeState { Module = module, EntryPoint = shader.ComputeEntryPoint } });
        using var cellsView = cells.CreateView();
        using var fogView = fog.CreateView();
        using var group = shader.CreateBindGroup0(gpu.Device, layout, buffer, cellsView, fogView);
        const uint rowSize = 256; // Copies between textures and buffers want rows this far apart.
        using var result = gpu.Device.CreateBuffer(new BufferDescriptor
            { Usage = BufferUsage.CopyDst | BufferUsage.CopySrc, Size = rowSize * Depth });
        using (var commands = gpu.Device.CreateCommandEncoder())
        {
            using (var pass = commands.BeginComputePass(new ComputePassDescriptor()))
            {
                pass.SetPipeline(pipeline);
                pass.SetBindGroup(0, group);
                pass.DispatchWorkgroups(1, 1, 1);
            }

            commands.CopyTextureToBuffer(new TexelCopyTextureInfo { Texture = fog },
                new TexelCopyBufferInfo { Buffer = result, Layout = new() { BytesPerRow = rowSize, RowsPerImage = 1 } },
                new Extent3D(1, 1, Depth));
            commands.FinishAndSubmit(gpu.Queue);
        }

        var texels = await gpu.ReadAsync<ushort>(result);
        for (var z = 0; z < Depth; z++)
        {
            var cellEnd = distance * (MathF.Pow(2, 5f * (z + 1) / Depth) - 1) / 31;
            var passing = MathF.Exp(-density * cellEnd);
            Assert.Equal(passing, HalfAt(z, 3), 2e-3f);
            Assert.Equal(light * (1 - passing), HalfAt(z, 0), 1e-2f);
        }

        float HalfAt(int z, int channel) =>
            (float)BitConverter.UInt16BitsToHalf(texels[z * (int)rowSize / sizeof(ushort) + channel]);

        Texture CreateGrid(TextureFormat format, TextureUsage usage) => gpu.Device.CreateTexture(new TextureDescriptor
        {
            Usage = usage, Dimension = TextureDimension.D3, Size = new Extent3D(1, 1, Depth), Format = format,
            MipLevelCount = 1, SampleCount = 1,
        });
    }
}
