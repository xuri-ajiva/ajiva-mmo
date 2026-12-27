using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Pipelines;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using GlmSharp;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class IndirectLightTests
{
    private const uint Size = 32;

    [Fact]
    public async Task Disocclusion_rejects_bounce_light_from_mismatched_previous_depth_while_keeping_ao()
    {
        await using var gpu = await TestGpu.StartAsync();
        var device = gpu.Device;
        IVisibilityBitmaskShader shader = new VisibilityBitmaskShader();

        var view = Matrix4x4.Identity;
        var projection = ReversedProjection.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 100f);
        Assert.True(Matrix4x4.Invert(projection, out var invProjection));

        // Reversed-Z depth at 4 m vs an occluder at 1.5 m in the previous frame.
        var depth4m = projection.M43 / 4f - projection.M33;
        var depth1_5m = projection.M43 / 1.5f - projection.M33;

        using var currentDepth = CreateDepth(gpu, depth4m);
        using var matchingPrevDepth = CreateDepth(gpu, depth4m);
        using var occludedPrevDepth = CreateDepth(gpu, depth1_5m);
        // Normals facing +Z (toward the camera) at the center, and facing inward around it so nearby samples emit light.
        using var normals = CreateColor(TextureFormat.RGBA8Unorm, (_, x, y) =>
        {
            var n = Vector3.Normalize(new Vector3(x < Size / 2 ? 0.6f : -0.6f, y < Size / 2 ? -0.6f : 0.6f, 0.5f));
            return [(byte)((n.X * 0.5f + 0.5f) * 255), (byte)((n.Y * 0.5f + 0.5f) * 255), (byte)((n.Z * 0.5f + 0.5f) * 255), 255];
        });
        // Bright red previous lit scene in RGBA16Float so linear sampling works without float32-filterable.
        var prevHalf = new byte[Size * Size * 8];
        for (var i = 0; i < Size * Size; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(prevHalf.AsSpan(i * 8), 0x4900); // 10.0 in FP16
            BinaryPrimitives.WriteUInt16LittleEndian(prevHalf.AsSpan(i * 8 + 6), 0x3C00); // 1.0 in FP16
        }

        using var prevColor16 = device.CreateTexture(new TextureDescriptor
        {
            Usage = TextureUsage.CopyDst | TextureUsage.TextureBinding,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(Size, Size, 1),
            Format = TextureFormat.RGBA16Float,
            MipLevelCount = 1,
            SampleCount = 1,
        });
        gpu.Queue.WriteTexture(new TexelCopyTextureInfo { Texture = prevColor16 }, prevHalf.AsSpan(),
            new TexelCopyBufferLayout { BytesPerRow = Size * 8, RowsPerImage = Size }, new Extent3D(Size, Size, 1));

        using var sampler = device.CreateSampler(new SamplerDescriptor { MagFilter = FilterMode.Linear, MinFilter = FilterMode.Linear })!;
        using var layout = shader.CreateBindGroupLayout0(device);
        using var pipelineLayout = shader.CreatePipelineLayout(device, layout);
        using var module = shader.CreateShaderModule(device);
        using var pipeline = device.CreateRenderPipelineSync(new RenderPipelineDescriptor
        {
            Layout = pipelineLayout,
            Vertex = new VertexState { Module = module, EntryPoint = shader.VertexEntryPoint },
            Primitive = new PrimitiveState { Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.CCW, CullMode = CullMode.Back },
            Fragment = new FragmentState
            {
                Module = module,
                EntryPoint = shader.FragmentEntryPoint,
                Targets = [new ColorTargetState { Format = IndirectLightPipeline.ResultFormat, WriteMask = ColorWriteMask.All }],
            },
        });
        using var uniformBuffer = device.CreateBuffer(new BufferDescriptor
        {
            Usage = BufferUsage.Uniform | BufferUsage.CopyDst,
            Size = (ulong)Marshal.SizeOf<VisibilityBitmaskShader.BitmaskUniforms>(),
        });
        var uniforms = new VisibilityBitmaskShader.BitmaskUniforms
        {
            ViewRef = view,
            InverseProjectionRef = invProjection,
            ViewToPreviousClipRef = projection,
            ViewportSize = new vec2(Size, Size),
            Radius = 4f,
            Thickness = 0.5f,
            ProjectionScale = MathF.Abs(projection.M22) * Size * 0.5f,
            MaxRadiusPixels = Size * 0.5f,
            SliceCount = 2,
            StepCount = 4,
            PreviousDepthScale = projection.M43,
            PreviousDepthOffset = projection.M33,
            HasPreviousDepth = 1u,
        };
        gpu.Queue.WriteBuffer(uniformBuffer, 0, new ReadOnlySpan<VisibilityBitmaskShader.BitmaskUniforms>(ref uniforms));

        var matched = await RunAsync(matchingPrevDepth);
        var disoccluded = await RunAsync(occludedPrevDepth);

        Assert.True(matched.X > 0.05f, $"Expected indirect red bounce when depths match, got {matched.X}.");
        Assert.Equal(0f, disoccluded.X, 1e-4f);
        Assert.Equal(matched.W, disoccluded.W, 1e-4f);

        async Task<Vector4> RunAsync(Texture previousDepth)
        {
            const uint half = Size / 2;
            const uint rowBytes = 256;
            using var output = device.CreateTexture(new TextureDescriptor
            {
                Usage = TextureUsage.RenderAttachment | TextureUsage.CopySrc,
                Dimension = TextureDimension.D2,
                Size = new Extent3D(half, half, 1),
                Format = IndirectLightPipeline.ResultFormat,
                MipLevelCount = 1,
                SampleCount = 1,
            });
            using var outView = output.CreateView();
            using var depthView = currentDepth.CreateView();
            using var prevDepthView = previousDepth.CreateView();
            using var normalView = normals.CreateView();
            using var prevColorView = prevColor16.CreateView();
            using var group = shader.CreateBindGroup0(device, layout, uniformBuffer, depthView, normalView,
                prevColorView, sampler, prevDepthView);
            using var readback = device.CreateBuffer(new BufferDescriptor
                { Usage = BufferUsage.CopyDst | BufferUsage.CopySrc, Size = rowBytes * half });
            using (var commands = device.CreateCommandEncoder())
            {
                using (var pass = commands.BeginRenderPass(new RenderPassDescriptor
                {
                    ColorAttachments =
                    [
                        new RenderPassColorAttachment { View = outView, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store },
                    ],
                }))
                {
                    pass.SetPipeline(pipeline);
                    pass.SetBindGroup(0, group);
                    pass.Draw(3, 1, 0, 0);
                }

                commands.CopyTextureToBuffer(new TexelCopyTextureInfo { Texture = output },
                    new TexelCopyBufferInfo { Buffer = readback, Layout = new() { BytesPerRow = rowBytes, RowsPerImage = half } },
                    new Extent3D(half, half, 1));
                commands.FinishAndSubmit(gpu.Queue);
            }

            var bytes = await gpu.ReadAsync<byte>(readback);
            var centerOffset = (int)((half / 2) * rowBytes + (half / 2) * 8);
            return new Vector4(
                (float)BinaryPrimitives.ReadHalfLittleEndian(bytes.AsSpan(centerOffset)),
                (float)BinaryPrimitives.ReadHalfLittleEndian(bytes.AsSpan(centerOffset + 2)),
                (float)BinaryPrimitives.ReadHalfLittleEndian(bytes.AsSpan(centerOffset + 4)),
                (float)BinaryPrimitives.ReadHalfLittleEndian(bytes.AsSpan(centerOffset + 6)));
        }

        Texture CreateColor(TextureFormat format, Func<int, uint, uint, byte[]> pixel)
        {
            var data = new byte[Size * Size * 4];
            for (uint y = 0; y < Size; y++)
            for (uint x = 0; x < Size; x++)
                pixel(0, x, y).CopyTo(data, (int)((y * Size + x) * 4));
            var tex = device.CreateTexture(new TextureDescriptor
            {
                Usage = TextureUsage.CopyDst | TextureUsage.TextureBinding,
                Dimension = TextureDimension.D2,
                Size = new Extent3D(Size, Size, 1),
                Format = format,
                MipLevelCount = 1,
                SampleCount = 1,
            });
            gpu.Queue.WriteTexture(new TexelCopyTextureInfo { Texture = tex }, data.AsSpan(),
                new TexelCopyBufferLayout { BytesPerRow = Size * 4, RowsPerImage = Size }, new Extent3D(Size, Size, 1));
            return tex;
        }
    }

    [Fact]
    public async Task Light_is_averaged_over_frames_until_something_else_was_in_front()
    {
        await using var gpu = await TestGpu.StartAsync();
        var device = gpu.Device;
        IIndirectAccumulateShader shader = new IndirectAccumulateShader();
        var projection = ReversedProjection.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 100f);
        Assert.True(Matrix4x4.Invert(projection, out var inverseProjection));
        using var depth = CreateDepth(gpu, projection.M43 / 4f - projection.M33);
        using var nearer = CreateDepth(gpu, projection.M43 / 1.5f - projection.M33);
        using var noisy = CreateHalf(TextureFormat.RGBA16Float, 0x3C00); // 1
        using var history = CreateHalf(TextureFormat.RGBA16Float, 0x4500); // 5
        using var frames = CreateHalf(TextureFormat.R16Float, 0x4200); // 3

        using var layout = shader.CreateBindGroupLayout0(device);
        using var pipelineLayout = shader.CreatePipelineLayout(device, layout);
        using var module = shader.CreateShaderModule(device);
        using var pipeline = device.CreateRenderPipelineSync(new RenderPipelineDescriptor
        {
            Layout = pipelineLayout,
            Vertex = new VertexState { Module = module, EntryPoint = shader.VertexEntryPoint },
            Primitive = new PrimitiveState { Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.CCW, CullMode = CullMode.Back },
            Fragment = new FragmentState
            {
                Module = module,
                EntryPoint = shader.FragmentEntryPoint,
                Targets =
                [
                    new ColorTargetState { Format = IndirectLightPipeline.ResultFormat, WriteMask = ColorWriteMask.All },
                    new ColorTargetState { Format = IndirectLightPipeline.FramesFormat, WriteMask = ColorWriteMask.All },
                ],
            },
        });
        using var uniformBuffer = device.CreateBuffer(new BufferDescriptor
        {
            Usage = BufferUsage.Uniform | BufferUsage.CopyDst,
            Size = (ulong)Marshal.SizeOf<IndirectAccumulateShader.AccumulateUniforms>(),
        });
        var uniforms = new IndirectAccumulateShader.AccumulateUniforms
        {
            InverseProjectionRef = inverseProjection,
            ViewToPreviousClipRef = projection,
            ViewportSize = new vec2(Size, Size),
            PreviousDepthScale = projection.M43,
            PreviousDepthOffset = projection.M33,
            HasHistory = 1u,
            MaxFrames = 24,
        };
        gpu.Queue.WriteBuffer(uniformBuffer, 0, new ReadOnlySpan<IndirectAccumulateShader.AccumulateUniforms>(ref uniforms));

        // The fourth frame counts a quarter.
        Assert.Equal((4f, 4f), await RunAsync(depth));
        Assert.Equal((1f, 1f), await RunAsync(nearer));

        async Task<(float Light, float Frames)> RunAsync(Texture previousDepth)
        {
            const uint half = Size / 2;
            const uint rowBytes = 256;
            using var light = CreateHalf(IndirectLightPipeline.ResultFormat, 0);
            using var count = CreateHalf(IndirectLightPipeline.FramesFormat, 0);
            using var lightView = light.CreateView();
            using var countView = count.CreateView();
            using var noisyView = noisy.CreateView();
            using var historyView = history.CreateView();
            using var framesView = frames.CreateView();
            using var depthView = depth.CreateView();
            using var previousDepthView = previousDepth.CreateView();
            using var group = shader.CreateBindGroup0(device, layout, uniformBuffer, noisyView, historyView, framesView,
                depthView, previousDepthView);
            using var readback = device.CreateBuffer(new BufferDescriptor
                { Usage = BufferUsage.CopyDst | BufferUsage.CopySrc, Size = 2 * rowBytes * half });
            using (var commands = device.CreateCommandEncoder())
            {
                using (var pass = commands.BeginRenderPass(new RenderPassDescriptor
                {
                    ColorAttachments =
                    [
                        new RenderPassColorAttachment { View = lightView, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store },
                        new RenderPassColorAttachment { View = countView, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store },
                    ],
                }))
                {
                    pass.SetPipeline(pipeline);
                    pass.SetBindGroup(0, group);
                    pass.Draw(3, 1, 0, 0);
                }

                commands.CopyTextureToBuffer(new TexelCopyTextureInfo { Texture = light },
                    new TexelCopyBufferInfo { Buffer = readback, Layout = new() { BytesPerRow = rowBytes, RowsPerImage = half } },
                    new Extent3D(half, half, 1));
                commands.CopyTextureToBuffer(new TexelCopyTextureInfo { Texture = count },
                    new TexelCopyBufferInfo { Buffer = readback, Layout = new() { Offset = rowBytes * half, BytesPerRow = rowBytes, RowsPerImage = half } },
                    new Extent3D(half, half, 1));
                commands.FinishAndSubmit(gpu.Queue);
            }

            var bytes = await gpu.ReadAsync<byte>(readback);
            var row = (int)(half / 2 * rowBytes);
            return ((float)BinaryPrimitives.ReadHalfLittleEndian(bytes.AsSpan(row + (int)half / 2 * 8)),
                (float)BinaryPrimitives.ReadHalfLittleEndian(bytes.AsSpan((int)(rowBytes * half) + row + (int)half / 2 * 2)));
        }

        // Half the size, filled with one 16-bit float.
        Texture CreateHalf(TextureFormat format, ushort bits)
        {
            const uint half = Size / 2;
            var texel = format == TextureFormat.R16Float ? 2u : 8u;
            var data = new ushort[half * half * texel / 2];
            Array.Fill(data, bits);
            var tex = device.CreateTexture(new TextureDescriptor
            {
                Usage = TextureUsage.RenderAttachment | TextureUsage.TextureBinding | TextureUsage.CopyDst | TextureUsage.CopySrc,
                Dimension = TextureDimension.D2,
                Size = new Extent3D(half, half, 1),
                Format = format,
                MipLevelCount = 1,
                SampleCount = 1,
            });
            gpu.Queue.WriteTexture(new TexelCopyTextureInfo { Texture = tex }, data.AsSpan(),
                new TexelCopyBufferLayout { BytesPerRow = half * texel, RowsPerImage = half }, new Extent3D(half, half, 1));
            return tex;
        }
    }

    private static Texture CreateDepth(TestGpu gpu, float clearValue)
    {
        var tex = gpu.Device.CreateTexture(new TextureDescriptor
        {
            Usage = TextureUsage.RenderAttachment | TextureUsage.TextureBinding,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(Size, Size, 1),
            Format = TextureFormat.Depth32Float,
            MipLevelCount = 1,
            SampleCount = 1,
        });
        using var viewTex = tex.CreateView();
        using var commands = gpu.Device.CreateCommandEncoder();
        using (commands.BeginRenderPass(new RenderPassDescriptor
        {
            ColorAttachments = [],
            DepthStencilAttachment = new RenderPassDepthStencilAttachment
            {
                View = viewTex, DepthLoadOp = LoadOp.Clear, DepthStoreOp = StoreOp.Store,
                DepthClearValue = clearValue, StencilReadOnly = true,
            },
        })) { }
        commands.FinishAndSubmit(gpu.Queue);
        return tex;
    }
}
