using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class SkyShaderTests
{
    private const uint ReflectionSize = 128, SkySize = 512;

    /// <summary>The compute shaders and the texture unit must agree on which texel of which face a direction is.</summary>
    [Fact]
    public async Task A_mirror_reflects_every_texel_of_the_sky_where_it_is()
    {
        await using var gpu = await TestGpu.StartAsync();
        // Level 2 of the sky is as fine as the sharpest reflections.
        var expected = new Vector4[ReflectionSize * ReflectionSize * 6];
        for (var i = 0; i < expected.Length; i++)
            expected[i] = new Vector4(i % ReflectionSize, i / ReflectionSize % ReflectionSize, i / (ReflectionSize * ReflectionSize), 1);

        var reflected = await ReflectAsync(gpu, (level, _) => level == 2 ? expected : null, ReflectionSize);

        for (var i = 0; i < expected.Length; i++)
            Assert.True(Vector4.Distance(expected[i], reflected[i]) < 0.05f, $"{i}: {expected[i]} became {reflected[i]}");
    }

    [Theory]
    [InlineData(32u)]
    [InlineData(4u)]
    public async Task Rough_surfaces_reflect_an_even_sky_unchanged(uint levelSize)
    {
        await using var gpu = await TestGpu.StartAsync();

        var reflected = await ReflectAsync(gpu, (_, size) => Filled(size, new Vector4(0.5f, 1, 2, 1)), levelSize);

        Assert.All(reflected, light => Assert.True(Vector4.Distance(new Vector4(0.5f, 1, 2, 1), light) < 0.01f, $"{light}"));
    }

    /// <summary>A sky of 1 + d·axis lights a matt surface with 1 + 2/3 N·axis, worked out by hand.</summary>
    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(0, 1, 0)]
    [InlineData(0, 0, 1)]
    public async Task Matt_surfaces_reflect_the_cosine_weighted_sky(float x, float y, float z)
    {
        const uint size = 16;
        var axis = new Vector3(x, y, z);
        await using var gpu = await TestGpu.StartAsync();
        var shader = new CompiledShaderManager().GetCurrentShader<ISkyIrradianceShader>();
        using var sky = CreateCube(gpu, size, 1);
        var light = new Vector4[size * size * 6];
        for (var i = 0; i < light.Length; i++)
            light[i] = new Vector4(new Vector3(1 + Vector3.Dot(axis, Direction(i, size))), 1);
        Write(gpu, sky, 0, size, light);
        using var coefficients = gpu.Device.CreateBuffer(new BufferDescriptor
            { Size = 9 * 16, Usage = BufferUsage.Storage | BufferUsage.CopySrc });
        using var view = Layers(sky, 0);
        Run(gpu, shader, shader.CreateBindGroupLayout0(gpu.Device, coefficientsMinSize: 0),
            layout => shader.CreateBindGroup0(gpu.Device, layout, view, coefficients), 1, 1);

        var c = await gpu.ReadAsync<Vector4>(coefficients);

        foreach (var n in (Vector3[])[axis, -axis, Vector3.Normalize(new Vector3(1, 2, -3))])
        {
            var diffuse = c[0] + c[1] * n.Y + c[2] * n.Z + c[3] * n.X + c[4] * (n.X * n.Y) + c[5] * (n.Y * n.Z) +
                          c[6] * (3 * n.Z * n.Z - 1) + c[7] * (n.X * n.Z) + c[8] * (n.X * n.X - n.Y * n.Y);
            Assert.Equal(1 + 2f / 3f * Vector3.Dot(axis, n), diffuse.X, 0.01f);
        }
    }

    /// <summary>The faces as the WebGPU specification lays them out: +X, -X, +Y, -Y, +Z, -Z.</summary>
    private static Vector3 Direction(int index, uint size)
    {
        var u = (index % size + 0.5f) / size * 2 - 1;
        var v = (index / size % size + 0.5f) / size * 2 - 1;
        return Vector3.Normalize((index / (size * size)) switch
        {
            0 => new Vector3(1, -v, -u),
            1 => new Vector3(-1, -v, u),
            2 => new Vector3(u, 1, v),
            3 => new Vector3(u, -1, -v),
            4 => new Vector3(u, -v, 1),
            _ => new Vector3(-u, -v, -1),
        });
    }

    /// <param name="skyLevel">What a level of the sky holds, given its number and size; black if null.</param>
    private static async Task<Vector4[]> ReflectAsync(TestGpu gpu, Func<uint, uint, Vector4[]?> skyLevel, uint size)
    {
        var shader = new CompiledShaderManager().GetCurrentShader<ISkyReflectionShader>();
        using var sky = CreateCube(gpu, SkySize, 6);
        for (var level = 0u; level < 6; level++)
            if (skyLevel(level, SkySize >> (int)level) is { } light) Write(gpu, sky, level, SkySize >> (int)level, light);
        using var result = CreateCube(gpu, size, 1);
        using var cube = sky.CreateView(new TextureViewDescriptor
        {
            Format = TextureFormat.RGBA16Float, Dimension = TextureViewDimension.Cube, Aspect = TextureAspect.All,
            MipLevelCount = 6, ArrayLayerCount = 6,
        });
        using var sampler = gpu.Device.CreateSampler(new SamplerDescriptor
            { MagFilter = FilterMode.Linear, MinFilter = FilterMode.Linear, MipmapFilter = MipmapFilterMode.Linear })
            ?? throw new InvalidOperationException("Dawn gave no sampler.");
        using var target = Layers(result, 0);
        Run(gpu, shader, shader.CreateBindGroupLayout0(gpu.Device),
            layout => shader.CreateBindGroup0(gpu.Device, layout, cube, sampler, target), (size + 7) / 8, 6);
        return await ReadAsync(gpu, result, size);
    }

    private static void Run(TestGpu gpu, IWgslShader shader, BindGroupLayout layout,
        Func<BindGroupLayout, BindGroup> bind, uint groups, uint layers)
    {
        using (layout)
        using (var pipelineLayout = gpu.Device.CreatePipelineLayout(new PipelineLayoutDescriptor { BindGroupLayouts = [layout] }))
        using (var module = gpu.Device.CreateShaderModuleWGSL(new ShaderModuleWGSLDescriptor { Code = shader.ShaderSource }))
        using (var pipeline = gpu.Device.CreateComputePipelineSync(new ComputePipelineDescriptor
                   { Layout = pipelineLayout, Compute = new ComputeState { Module = module, EntryPoint = "main" } }))
        using (var group = bind(layout))
        using (var commands = gpu.Device.CreateCommandEncoder())
        {
            using (var pass = commands.BeginComputePass())
            {
                pass.SetPipeline(pipeline);
                pass.SetBindGroup(0, group);
                pass.DispatchWorkgroups(groups, groups, layers);
            }

            commands.FinishAndSubmit(gpu.Queue);
        }
    }

    private static Vector4[] Filled(uint size, Vector4 light)
    {
        var texels = new Vector4[size * size * 6];
        Array.Fill(texels, light);
        return texels;
    }

    private static Texture CreateCube(TestGpu gpu, uint size, uint levels) => gpu.Device.CreateTexture(new TextureDescriptor
    {
        Usage = TextureUsage.TextureBinding | TextureUsage.StorageBinding | TextureUsage.CopyDst | TextureUsage.CopySrc,
        Dimension = TextureDimension.D2,
        Size = new Extent3D(size, size, 6),
        Format = TextureFormat.RGBA16Float,
        MipLevelCount = levels,
        SampleCount = 1,
    });

    private static TextureView Layers(Texture texture, uint level) => texture.CreateView(new TextureViewDescriptor
    {
        Format = TextureFormat.RGBA16Float, Dimension = TextureViewDimension.D2Array, Aspect = TextureAspect.All,
        BaseMipLevel = level, MipLevelCount = 1, ArrayLayerCount = 6,
    });

    private static void Write(TestGpu gpu, Texture texture, uint level, uint size, Vector4[] light)
    {
        var halves = new byte[light.Length * 8];
        var values = MemoryMarshal.Cast<Vector4, float>(light);
        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(halves.AsSpan(i * 2), ToHalf(values[i]));
        gpu.Queue.WriteTexture(new TexelCopyTextureInfo { Texture = texture, MipLevel = level, Aspect = TextureAspect.All },
            halves, new TexelCopyBufferLayout { BytesPerRow = size * 8, RowsPerImage = size }, new Extent3D(size, size, 6));
    }

    private static async Task<Vector4[]> ReadAsync(TestGpu gpu, Texture texture, uint size)
    {
        var stride = Math.Max(size * 8, 256); // Rows of a copy start at multiples of 256 bytes.
        using var buffer = gpu.Device.CreateBuffer(new BufferDescriptor
            { Size = stride * size * 6, Usage = BufferUsage.CopyDst | BufferUsage.CopySrc });
        using (var commands = gpu.Device.CreateCommandEncoder())
        {
            commands.CopyTextureToBuffer(new TexelCopyTextureInfo { Texture = texture }, new TexelCopyBufferInfo
                { Buffer = buffer, Layout = new TexelCopyBufferLayout { BytesPerRow = stride, RowsPerImage = size } },
                new Extent3D(size, size, 6));
            commands.FinishAndSubmit(gpu.Queue);
        }

        var halves = await gpu.ReadAsync<byte>(buffer);
        var texels = new Vector4[size * size * 6];
        for (var i = 0; i < texels.Length; i++)
        {
            var texel = halves.AsSpan((int)(i / size * stride + i % size * 8));
            for (var channel = 0; channel < 4; channel++)
                texels[i][channel] = (float)BinaryPrimitives.ReadHalfLittleEndian(texel[(channel * 2)..]);
        }

        return texels;
    }

    /// <summary>For 0 and the half type's normal numbers. GlmSharp declares a System.Half too, so it can't be named here.</summary>
    private static ushort ToHalf(float value)
    {
        if (value == 0) return 0;
        var bits = BitConverter.SingleToInt32Bits(value);
        return (ushort)((bits >> 16 & 0x8000) | ((bits & 0x7FFFFFFF) - 0x38000000 + 0x1000) >> 13);
    }
}
