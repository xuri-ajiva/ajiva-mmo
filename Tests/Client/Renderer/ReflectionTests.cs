using System.Buffers.Binary;
using System.Numerics;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Pipelines;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using GlmSharp;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class ReflectionTests
{
    private const uint RowBytes = 512;

    [Fact]
    public async Task The_last_texel_of_an_odd_row_holds_the_nearest_of_three()
    {
        await using var gpu = await TestGpu.StartAsync();
        var device = gpu.Device;
        INearestDepthShader shader = new NearestDepthShader();
        float[] depths =
        [
            0.1f, 0.2f, 0.3f, 0.1f, 0.9f,
            0.4f, 0.1f, 0.1f, 0.1f, 0.1f,
            0.1f, 0.1f, 0.1f, 0.8f, 0.1f,
        ];
        using var finer = device.CreateTexture(Describe(5, 3, TextureFormat.R32Float, TextureUsage.CopyDst | TextureUsage.TextureBinding));
        gpu.Queue.WriteTexture(new TexelCopyTextureInfo { Texture = finer }, depths.AsSpan(),
            new TexelCopyBufferLayout { BytesPerRow = 5 * sizeof(float), RowsPerImage = 3 }, new Extent3D(5, 3, 1));
        using var level = device.CreateTexture(Describe(2, 1, TextureFormat.R32Float, TextureUsage.StorageBinding | TextureUsage.CopySrc));
        using var layout = shader.CreateBindGroupLayout0(device);
        using var pipelineLayout = shader.CreatePipelineLayout(device, layout);
        using var module = shader.CreateShaderModule(device);
        using var pipeline = device.CreateComputePipelineSync(new ComputePipelineDescriptor
        {
            Layout = pipelineLayout,
            Compute = new ComputeState { Module = module, EntryPoint = shader.ComputeEntryPoint },
        });
        using var finerView = finer.CreateView();
        using var levelView = level.CreateView();
        using var group = shader.CreateBindGroup0(device, layout, finerView, levelView);
        using var readback = Readback(gpu, 1);
        using (var commands = device.CreateCommandEncoder())
        {
            using (var pass = commands.BeginComputePass(new ComputePassDescriptor()))
            {
                pass.SetPipeline(pipeline);
                pass.SetBindGroup(0, group);
                pass.DispatchWorkgroups(1, 1, 1);
            }

            Copy(commands, level, readback, 2, 1);
            commands.FinishAndSubmit(gpu.Queue);
        }

        var bytes = await gpu.ReadAsync<byte>(readback);
        Assert.Equal(0.4f, BinaryPrimitives.ReadSingleLittleEndian(bytes));
        Assert.Equal(0.9f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(4)));
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(0.05f)]
    public async Task A_smooth_floor_mirrors_the_wall_behind_it_through_the_fog(float fogDensity)
    {
        const uint size = 64;
        const float wallDistance = 10f;
        await using var gpu = await TestGpu.StartAsync();
        var device = gpu.Device;
        IReflectionTraceShader shader = new ReflectionTraceShader();
        // One metre above a floor, looking level at a wall.
        var projection = ReversedProjection.CreatePerspectiveFieldOfView(MathF.PI / 2f, 1f, 0.1f, 100f);
        Assert.True(Matrix4x4.Invert(projection, out var inverseProjection));

        var depths = new float[size * size];
        var normals = new byte[size * size * 4];
        var colors = new byte[size * size * 4];
        var surfaces = new byte[size * size * 4];
        var distances = new float[size * size * 2];
        for (var i = 0; i < size * size; i++)
        {
            var down = -(1f - 2f * (i / (int)size + 0.5f) / size);
            var distance = down > 0 ? MathF.Min(1f / down, wallDistance) : wallDistance;
            var isFloor = distance < wallDistance;
            depths[i] = projection.M43 / distance - projection.M33;
            var facing = (isFloor ? Vector3.UnitY : Vector3.UnitZ) * 0.5f + new Vector3(0.5f);
            (normals[i * 4], normals[i * 4 + 1], normals[i * 4 + 2]) = ((byte)(facing.X * 255), (byte)(facing.Y * 255), (byte)(facing.Z * 255));
            colors[i * 4] = isFloor ? (byte)0 : (byte)255;
            colors[i * 4 + 3] = 255;
            surfaces[i * 4 + 1] = 10;
            distances[i * 2 + 1] = distance;
        }

        using var depth = DepthOf(gpu, depths, size);
        using var normal = Upload(gpu, normals.AsSpan(), size, TextureFormat.RGBA8Unorm, 4);
        using var color = Upload(gpu, colors.AsSpan(), size, TextureFormat.RGBA8Unorm, 4);
        using var surface = Upload(gpu, surfaces.AsSpan(), size, TextureFormat.RGBA8Unorm, 4);
        using var previousDistance = Upload(gpu, distances.AsSpan(), size, TextureFormat.RG32Float, 8);
        // Nearer than anything, so every step is a single pixel.
        using var pyramid = Upload(gpu, Enumerable.Repeat(1f, (int)(size * size)).ToArray().AsSpan(), size, TextureFormat.R32Float, 4);

        using var uniforms = Uniform(gpu, new ReflectionTraceShader.TraceUniforms
        {
            ViewRef = Matrix4x4.Identity, InverseViewRef = Matrix4x4.Identity, ProjectionRef = projection,
            InverseProjectionRef = inverseProjection, ViewToPreviousClipRef = projection, ViewportSize = new vec2(size, size),
            DepthScale = projection.M43, DepthOffset = projection.M33, MaxRoughness = 1, Thickness = 0.5f, MaxSteps = 256, Levels = 1,
        });
        using var fog = Uniform(gpu, new FogUniforms
        {
            Density = fogDensity, Distance = fogDensity > 0 ? 50 : 0, InverseFalloff = 0, ColorRef = Vector3.One, SkyStrength = 1,
        });
        using var sky = Uniform(gpu, new SkyDiffuseUniforms { C0 = new vec4(0, 1, 0, 0) });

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
                    new ColorTargetState { Format = ReflectionPipeline.LightFormat, WriteMask = ColorWriteMask.All },
                    new ColorTargetState { Format = ReflectionPipeline.RayDistanceFormat, WriteMask = ColorWriteMask.All },
                ],
            },
        });
        using var sampler = device.CreateSampler(new SamplerDescriptor { MagFilter = FilterMode.Linear, MinFilter = FilterMode.Linear })!;
        using var light = device.CreateTexture(Describe(size, size, ReflectionPipeline.LightFormat,
            TextureUsage.RenderAttachment | TextureUsage.CopySrc));
        using var rayDistance = device.CreateTexture(Describe(size, size, ReflectionPipeline.RayDistanceFormat, TextureUsage.RenderAttachment));
        using var lightView = light.CreateView();
        using var rayDistanceView = rayDistance.CreateView();
        using var depthView = depth.CreateView();
        using var normalView = normal.CreateView();
        using var colorView = color.CreateView();
        using var surfaceView = surface.CreateView();
        using var previousDistanceView = previousDistance.CreateView();
        using var pyramidView = pyramid.CreateView();
        using var group = shader.CreateBindGroup0(device, layout, uniforms, fog, sky, depthView, pyramidView, normalView, surfaceView,
            colorView, sampler, previousDistanceView);
        using var readback = Readback(gpu, size);
        using (var commands = device.CreateCommandEncoder())
        {
            using (var pass = commands.BeginRenderPass(new RenderPassDescriptor
            {
                ColorAttachments =
                [
                    new RenderPassColorAttachment { View = lightView, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store },
                    new RenderPassColorAttachment { View = rayDistanceView, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store },
                ],
            }))
            {
                pass.SetPipeline(pipeline);
                pass.SetBindGroup(0, group);
                pass.Draw(3, 1, 0, 0);
            }

            Copy(commands, light, readback, size, size);
            commands.FinishAndSubmit(gpu.Queue);
        }

        var bytes = await gpu.ReadAsync<byte>(readback);
        // This floor pixel is seen at 1 m / 0.45 down; from there it is another 7.8 m along the floor to the wall.
        const int row = 46;
        var slope = -(1f - 2f * (row + 0.5f) / size);
        var way = (wallDistance - 1f / slope) * MathF.Sqrt(1 + slope * slope);
        var through = MathF.Exp(-fogDensity * way);
        var mirrored = At(32, row);
        Assert.Equal(1f, mirrored.W, 0.02f);
        Assert.Equal(through, mirrored.X, 0.05f);
        Assert.Equal(1f - through, mirrored.Y, 0.05f);

        Vector4 At(int x, int y)
        {
            var at = bytes.AsSpan(y * (int)RowBytes + x * 8);
            return new Vector4((float)BinaryPrimitives.ReadHalfLittleEndian(at), (float)BinaryPrimitives.ReadHalfLittleEndian(at[2..]),
                (float)BinaryPrimitives.ReadHalfLittleEndian(at[4..]), (float)BinaryPrimitives.ReadHalfLittleEndian(at[6..]));
        }
    }

    private static TextureDescriptor Describe(uint width, uint height, TextureFormat format, TextureUsage usage) => new()
    {
        Usage = usage,
        Dimension = TextureDimension.D2,
        Size = new Extent3D(width, height, 1),
        Format = format,
        MipLevelCount = 1,
        SampleCount = 1,
    };

    private static Texture Upload<T>(TestGpu gpu, Span<T> texels, uint size, TextureFormat format, uint texelBytes) where T : unmanaged
    {
        var texture = gpu.Device.CreateTexture(Describe(size, size, format, TextureUsage.CopyDst | TextureUsage.TextureBinding));
        gpu.Queue.WriteTexture(new TexelCopyTextureInfo { Texture = texture }, texels,
            new TexelCopyBufferLayout { BytesPerRow = size * texelBytes, RowsPerImage = size }, new Extent3D(size, size, 1));
        return texture;
    }

    private static WebGpuSharp.Buffer Uniform<T>(TestGpu gpu, T value) where T : unmanaged
    {
        var buffer = gpu.Device.CreateBuffer(new BufferDescriptor
        {
            Usage = BufferUsage.Uniform | BufferUsage.CopyDst,
            Size = (ulong)System.Runtime.CompilerServices.Unsafe.SizeOf<T>(),
        });
        gpu.Queue.WriteBuffer(buffer, 0, new ReadOnlySpan<T>(ref value));
        return buffer;
    }

    private static WebGpuSharp.Buffer Readback(TestGpu gpu, uint rows) => gpu.Device.CreateBuffer(new BufferDescriptor
        { Usage = BufferUsage.CopyDst | BufferUsage.CopySrc, Size = RowBytes * rows });

    private static void Copy(CommandEncoder commands, Texture texture, WebGpuSharp.Buffer readback, uint width, uint height) =>
        commands.CopyTextureToBuffer(new TexelCopyTextureInfo { Texture = texture },
            new TexelCopyBufferInfo { Buffer = readback, Layout = new() { BytesPerRow = RowBytes, RowsPerImage = height } },
            new Extent3D(width, height, 1));

    /// <summary>Depth textures take no uploads, so each row, which has a single depth, is cleared to it.</summary>
    private static Texture DepthOf(TestGpu gpu, float[] depths, uint size)
    {
        var texture = gpu.Device.CreateTexture(Describe(size, size, TextureFormat.Depth32Float,
            TextureUsage.RenderAttachment | TextureUsage.TextureBinding));
        using var view = texture.CreateView();
        using var module = gpu.Device.CreateShaderModuleWGSL("Rows", new ShaderModuleWGSLDescriptor
        {
            Code = $$"""
                     @vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {
                         return vec4f(vec2f(f32((i << 1u) & 2u), f32(i & 2u)) * 2.0 - 1.0, 0.0, 1.0);
                     }
                     const depths = array<f32, {{size}}>({{string.Join(", ", Enumerable.Range(0, (int)size).Select(row =>
                         depths[row * size].ToString("R", System.Globalization.CultureInfo.InvariantCulture)))}});
                     @fragment fn fs(@builtin(position) p: vec4f) -> @builtin(frag_depth) f32 {
                         var rows = depths;
                         return rows[u32(p.y)];
                     }
                     """,
        });
        using var pipeline = gpu.Device.CreateRenderPipelineSync(new RenderPipelineDescriptor
        {
            Layout = null,
            Vertex = new VertexState { Module = module, EntryPoint = "vs" },
            Primitive = new PrimitiveState { Topology = PrimitiveTopology.TriangleList },
            DepthStencil = new DepthStencilState
            {
                Format = TextureFormat.Depth32Float, DepthCompare = CompareFunction.Always, DepthWriteEnabled = OptionalBool.True,
                StencilFront = new StencilFaceState { Compare = CompareFunction.Always },
                StencilBack = new StencilFaceState { Compare = CompareFunction.Always },
            },
            Fragment = new FragmentState { Module = module, EntryPoint = "fs", Targets = [] },
        });
        using var commands = gpu.Device.CreateCommandEncoder();
        using (var pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            ColorAttachments = [],
            DepthStencilAttachment = new RenderPassDepthStencilAttachment
            {
                View = view, DepthLoadOp = LoadOp.Clear, DepthStoreOp = StoreOp.Store, DepthClearValue = 0, StencilReadOnly = true,
            },
        }))
        {
            pass.SetPipeline(pipeline);
            pass.Draw(3, 1, 0, 0);
        }

        commands.FinishAndSubmit(gpu.Queue);
        return texture;
    }
}
