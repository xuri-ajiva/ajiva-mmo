using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Pipelines;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using GlmSharp;
using WebGpuSharp;
using Xunit;
using Buffer = WebGpuSharp.Buffer;

namespace Tests.Client.Renderer;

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
        var uniforms = new FogUniforms { ForwardRef = Vector3.UnitZ, Distance = distance };
        using var buffer = gpu.Device.CreateBuffer(new BufferDescriptor
        {
            Usage = BufferUsage.Uniform | BufferUsage.CopyDst,
            Size = (ulong)Marshal.SizeOf<FogUniforms>(),
        });
        gpu.Queue.WriteBuffer(buffer, 0, new ReadOnlySpan<FogUniforms>(ref uniforms));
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

    [Fact]
    public async Task Point_light_fog_stays_steady_as_the_camera_moves_toward_it()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var harness = new FogScatterHarness(gpu);
        var lamp = new LightData
        {
            Position = new vec3(0, 0, 20),
            Type = 1,
            Color = new vec3(4, 4, 4),
            Radius = 10,
        };
        var baseUniforms = new FogUniforms
        {
            Density = 0.05f,
            ForwardRef = Vector3.UnitZ,
            Distance = 80f,
            ColorRef = Vector3.One,
            Anisotropy = 0.5f,
            LampStrength = 1f,
            SkyStrength = 0f,
            SunStrength = 0f,
        };

        var totals = new float[16];
        for (var i = 0; i < totals.Length; i++)
        {
            var uniforms = baseUniforms;
            uniforms.CameraPositionRef = new Vector3(0, 0, i * 0.25f);
            var slices = await harness.RunAsync(uniforms, skyLight: Vector3.Zero, [lamp]);
            totals[i] = slices[^1].X;
            Assert.True(totals[i] > 0.1f, $"Expected visible point-light fog at step {i}, got {totals[i]}.");
        }

        for (var i = 1; i < totals.Length; i++)
        {
            var ratio = totals[i] / totals[i - 1];
            Assert.InRange(ratio, 0.99f, 1.04f);
        }
    }

    [Fact]
    public async Task Start_distance_and_fade_leave_near_air_clear_and_ramp_smoothly()
    {
        const float density = 0.05f, distance = 60f, sky = 3f, start = 10f, fade = 20f;
        await using var gpu = await TestGpu.StartAsync();
        using var harness = new FogScatterHarness(gpu);
        var uniforms = new FogUniforms
        {
            Density = density,
            ForwardRef = Vector3.UnitZ,
            Distance = distance,
            ColorRef = Vector3.One,
            SkyStrength = 1f,
            StartDistance = start,
            FadeDistance = fade,
        };

        var slices = await harness.RunAsync(uniforms, new Vector3(sky), []);
        for (var z = 0; z < Depth; z++)
        {
            var cellEnd = distance * (MathF.Pow(2, 5f * (z + 1) / Depth) - 1) / 31;
            var rampEnd = start + fade;
            float optical;
            if (cellEnd <= start)
                optical = 0;
            else if (cellEnd <= rampEnd)
                optical = density * (cellEnd - start) * (cellEnd - start) / (2 * fade);
            else
                optical = density * (fade * 0.5f + (cellEnd - rampEnd));

            var passing = MathF.Exp(-optical);
            Assert.Equal(passing, slices[z].W, 3e-3f);
            Assert.Equal(sky * (1 - passing), slices[z].X, 1.5e-2f);
        }
    }

    [Fact]
    public async Task Patchy_fog_has_banks_and_clear_air_and_repeats_with_its_drift()
    {
        const float density = 0.02f;
        await using var gpu = await TestGpu.StartAsync();
        using var harness = new FogScatterHarness(gpu);
        var uniforms = new FogUniforms
        {
            Density = density,
            ForwardRef = Vector3.UnitZ,
            Distance = 60f,
            ColorRef = Vector3.One,
            Patchiness = 1f,
            PatchFrequency = 0.1f,
        };

        var passing = new List<float>();
        for (var i = 0; i < 24; i++)
            passing.Add((await harness.RunAsync(uniforms with { CameraPosition = new vec3(i * 37f, 0, i * 11f) }, Vector3.Zero, []))[^1].W);
        var even = MathF.Exp(-density * 60f);
        Assert.True(passing.Max() > even * 1.25f && passing.Min() < even * 0.8f, $"From {passing.Min()} to {passing.Max()}, even {even}.");
        Assert.Equal(density * 60f, passing.Average(p => -MathF.Log(p)), 0.3f);

        var carried = (await harness.RunAsync(uniforms with { PatchDrift = new vec3(3, 0, 0) }, Vector3.Zero, []))[^1].W;
        var around = (await harness.RunAsync(uniforms with { PatchDrift = new vec3(256, 256, 256) }, Vector3.Zero, []))[^1].W;
        Assert.NotEqual(passing[0], carried, 1e-3f);
        Assert.Equal(passing[0], around, 2e-3f);
    }

    [Fact]
    public async Task Distant_point_light_does_not_sparkle_across_xy_froxels()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var harness = new FogScatterHarness(gpu);
        // Same XY froxel angular size as a 160x90 grid at 75 deg vertical FOV, projected onto a 1x1 ray.
        const float cellWidthAt40 = 0.68f;
        var baseUniforms = new FogUniforms
        {
            Density = 0.02f,
            ForwardRef = Vector3.UnitZ,
            RightRef = new Vector3(cellWidthAt40 / 80f, 0, 0),
            UpRef = new Vector3(0, cellWidthAt40 / 80f, 0),
            Distance = 80f,
            ColorRef = Vector3.One,
            Anisotropy = 0.5f,
            LampStrength = 1f,
        };

        var peaks = new float[8];
        for (var i = 0; i < peaks.Length; i++)
        {
            // Sweep from froxel centre (x = 0) to the boundary between froxels (x = 0.5 * cellWidth).
            var x = i / 7f * (cellWidthAt40 * 0.5f);
            var lamp = new LightData
            {
                Position = new vec3(x, 0, 40),
                Type = 1,
                Color = new vec3(8, 8, 8),
                Radius = 10,
            };
            var slices = await harness.RunAsync(baseUniforms, Vector3.Zero, [lamp]);
            peaks[i] = slices[^1].X;
            Assert.True(peaks[i] > 0.01f, $"Expected visible distant lamp fog at step {i}, got {peaks[i]}.");
        }

        Assert.InRange(peaks[0] / peaks[^1], 1.0f, 1.25f);
    }

    [Fact]
    public async Task Temporal_reprojection_blends_history_when_camera_moves()
    {
        const float density = 0.04f, distance = 60f, sky = 4f, weight = 0.75f;
        await using var gpu = await TestGpu.StartAsync();
        using var harness = new FogScatterHarness(gpu);
        var projection = ReversedProjection.CreatePerspectiveFieldOfView(1.1f, 16f / 9f, 0.1f, 500f);
        var cam0 = new CameraView(Vector3.Zero, Matrix4x4.CreateLookAt(Vector3.Zero, Vector3.UnitZ, Vector3.UnitY), projection);
        var cam1 = new CameraView(new Vector3(0, 0, 0.5f),
            Matrix4x4.CreateLookAt(new Vector3(0, 0, 0.5f), new Vector3(0, 0, 1.5f), Vector3.UnitY), projection);
        var (forward, right, up) = cam0.Rays;
        var baseUniforms = new FogUniforms
        {
            Density = density,
            ForwardRef = forward,
            RightRef = right,
            UpRef = up,
            Distance = distance,
            ColorRef = Vector3.One,
            SkyStrength = 1f,
        };

        // Frame 1: bright sky, no history.
        var frame1 = await harness.RunAsync(baseUniforms, new Vector3(sky), []);
        // Frame 2: dark sky with camera moved forward 0.5 m and 75% history from frame 1.
        var movedUniforms = baseUniforms;
        movedUniforms.CameraPositionRef = cam1.Position;
        var temporal = new FogScatterShader.TemporalUniforms
        {
            PrevViewProjectionRef = cam0.ViewProjectionMatrix,
            JitterRef = new Vector3(0.5f),
            HistoryWeight = weight,
            PrevDistance = distance,
        };
        var frame2 = await harness.RunAsync(movedUniforms, Vector3.Zero, [], temporal);

        // Well inside frame 1's frustum (slice 32 is ~9 m ahead): integrated light should retain ~75% of frame 1.
        Assert.Equal(frame1[32].X * weight, frame2[32].X, 0.05f);
        Assert.Equal(frame1[32].W, frame2[32].W, 0.02f);
    }

    [Fact]
    public async Task Beam_saturation_boosts_colored_glass_sun_beams_and_leaves_neutral_unchanged()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var harness = new FogScatterHarness(gpu);
        // Set stained glass tint (reddish) at height 1 so every ray sample sees it.
        harness.SetGlass(new Vector4(0.8f, 0.2f, 0.2f, 1.0f));
        var sun = new LightData
        {
            Position = new vec3(0, 0, -1),
            Type = 0,
            Color = new vec3(4, 4, 4),
        };
        var shadow = new ShadowUniforms
        {
            Enabled = 1,
            LightIndex = 0,
            CascadeCount = 1,
            SplitFar = new vec4(100, 100, 100, 100),
            GlassCascades = 1,
            Cascade0Ref = Matrix4x4.CreateScale(0.001f),
        };
        var baseUniforms = new FogUniforms
        {
            Density = 0.05f,
            ForwardRef = Vector3.UnitZ,
            Distance = 60f,
            ColorRef = Vector3.One,
            Anisotropy = 0f,
            SunStrength = 1f,
            BeamSaturation = 1f,
        };

        var normal = (await harness.RunAsync(baseUniforms, Vector3.Zero, [sun], shadowOverride: shadow))[^1];
        var boosted = (await harness.RunAsync(baseUniforms with { BeamSaturation = 2f }, Vector3.Zero, [sun], shadowOverride: shadow))[^1];
        var desaturated = (await harness.RunAsync(baseUniforms with { BeamSaturation = 0f }, Vector3.Zero, [sun], shadowOverride: shadow))[^1];

        Assert.True(boosted.X > normal.X, $"Expected boosted red ({boosted.X}) > normal red ({normal.X}).");
        Assert.True(boosted.Y < normal.Y, $"Expected boosted green ({boosted.Y}) < normal green ({normal.Y}).");
        Assert.Equal(desaturated.X, desaturated.Y, 1e-2f);
        Assert.Equal(desaturated.X, desaturated.Z, 1e-2f);
    }

    /// <summary>Runs <see cref="FogScatterShader"/> and <see cref="FogIntegrateShader"/> on a 1x1x64 ray.</summary>
    private sealed class FogScatterHarness : IDisposable
    {
        private const uint RowSize = 256;
        private readonly TestGpu _gpu;
        private readonly BindGroupLayout _scatterLayout, _integrateLayout;
        private readonly ComputePipeline _scatterPipeline, _integratePipeline;
        private readonly Buffer _fogUniforms, _temporalUniforms, _sceneUniforms, _shadowUniforms, _skyUniforms, _lights, _clusters, _readback;
        private readonly Texture _cellsA, _cellsB, _fog, _shadowMap, _glassMap, _lightShadows;
        private readonly TextureView _cellsAView, _cellsBView, _fogView, _shadowView, _glassView, _lightShadowsView;
        private readonly Sampler _compareSampler, _linearSampler;
        private readonly BindGroup[] _scatterGroups, _integrateGroups;
        private bool _writeSecond;

        public FogScatterHarness(TestGpu gpu)
        {
            _gpu = gpu;
            var device = gpu.Device;
            IFogScatterShader scatter = new FogScatterShader();
            IFogIntegrateShader integrate = new FogIntegrateShader();
            _scatterLayout = scatter.CreateBindGroupLayout0(device, lightsBufferMinSize: 0, clusterLightsMinSize: 0);
            _integrateLayout = integrate.CreateBindGroupLayout0(device);
            using (var layout = scatter.CreatePipelineLayout(device, _scatterLayout))
            using (var module = scatter.CreateShaderModule(device))
                _scatterPipeline = device.CreateComputePipelineSync(new ComputePipelineDescriptor
                    { Layout = layout, Compute = new ComputeState { Module = module, EntryPoint = scatter.ComputeEntryPoint } });
            using (var layout = integrate.CreatePipelineLayout(device, _integrateLayout))
            using (var module = integrate.CreateShaderModule(device))
                _integratePipeline = device.CreateComputePipelineSync(new ComputePipelineDescriptor
                    { Layout = layout, Compute = new ComputeState { Module = module, EntryPoint = integrate.ComputeEntryPoint } });

            _fogUniforms = CreateBuffer(BufferUsage.Uniform | BufferUsage.CopyDst, Marshal.SizeOf<FogUniforms>());
            _temporalUniforms = CreateBuffer(BufferUsage.Uniform | BufferUsage.CopyDst, Marshal.SizeOf<FogScatterShader.TemporalUniforms>());
            _sceneUniforms = CreateBuffer(BufferUsage.Uniform | BufferUsage.CopyDst, Marshal.SizeOf<SceneUniform>());
            _shadowUniforms = CreateBuffer(BufferUsage.Uniform | BufferUsage.CopyDst, Marshal.SizeOf<ShadowUniforms>());
            _skyUniforms = CreateBuffer(BufferUsage.Uniform | BufferUsage.CopyDst, Marshal.SizeOf<SkyAverage>());
            _lights = CreateBuffer(BufferUsage.Storage | BufferUsage.CopyDst, Marshal.SizeOf<LightData>() * 8);
            _clusters = CreateBuffer(BufferUsage.Storage | BufferUsage.CopyDst, sizeof(uint) * 4);
            _readback = CreateBuffer(BufferUsage.CopyDst | BufferUsage.CopySrc, (int)(RowSize * Depth));

            _cellsA = Create3d(TextureUsage.StorageBinding | TextureUsage.TextureBinding);
            _cellsB = Create3d(TextureUsage.StorageBinding | TextureUsage.TextureBinding);
            _fog = Create3d(TextureUsage.StorageBinding | TextureUsage.CopySrc);
            _cellsAView = _cellsA.CreateView();
            _cellsBView = _cellsB.CreateView();
            _fogView = _fog.CreateView();

            _shadowMap = device.CreateTexture(new TextureDescriptor
            {
                Usage = TextureUsage.TextureBinding | TextureUsage.RenderAttachment, Dimension = TextureDimension.D2, Size = new Extent3D(1, 1, 1),
                Format = TextureFormat.Depth32Float, MipLevelCount = 1, SampleCount = 1,
            });
            _shadowView = _shadowMap.CreateView(new TextureViewDescriptor
                { Dimension = TextureViewDimension.D2Array, ArrayLayerCount = 1, Format = TextureFormat.Depth32Float });
            using (var layerView = _shadowMap.CreateView(new TextureViewDescriptor
                { Dimension = TextureViewDimension.D2, ArrayLayerCount = 1, Format = TextureFormat.Depth32Float }))
            using (var init = device.CreateCommandEncoder())
            {
                using (init.BeginRenderPass(new RenderPassDescriptor
                {
                    ColorAttachments = [],
                    DepthStencilAttachment = new RenderPassDepthStencilAttachment
                    {
                        View = layerView, DepthLoadOp = LoadOp.Clear, DepthStoreOp = StoreOp.Store,
                        DepthClearValue = 1.0f, StencilReadOnly = true,
                    },
                })) { }
                init.FinishAndSubmit(gpu.Queue);
            }

            _glassMap = device.CreateTexture(new TextureDescriptor
            {
                Usage = TextureUsage.TextureBinding | TextureUsage.CopyDst, Dimension = TextureDimension.D2, Size = new Extent3D(1, 1, 1),
                Format = TextureFormat.RGBA8Unorm, MipLevelCount = 1, SampleCount = 1,
            });
            _glassView = _glassMap.CreateView(new TextureViewDescriptor
                { Dimension = TextureViewDimension.D2Array, ArrayLayerCount = 1, Format = TextureFormat.RGBA8Unorm });
            _lightShadows = device.CreateTexture(new TextureDescriptor
            {
                Usage = TextureUsage.TextureBinding, Dimension = TextureDimension.D2, Size = new Extent3D(1, 1, 6),
                Format = TextureFormat.Depth32Float, MipLevelCount = 1, SampleCount = 1,
            });
            _lightShadowsView = _lightShadows.CreateView(new TextureViewDescriptor
                { Dimension = TextureViewDimension.CubeArray, ArrayLayerCount = 6, Format = TextureFormat.Depth32Float });

            _compareSampler = device.CreateSampler(new SamplerDescriptor { Compare = CompareFunction.LessEqual })!;
            _linearSampler = device.CreateSampler(new SamplerDescriptor { MagFilter = FilterMode.Linear, MinFilter = FilterMode.Linear })!;

            _scatterGroups =
            [
                scatter.CreateBindGroup0(device, _scatterLayout, _fogUniforms, _sceneUniforms, _lights,
                    _clusters, _shadowUniforms, _shadowView, _compareSampler, _glassView, _linearSampler, _skyUniforms,
                    _lightShadowsView, _lightShadowsView, _lightShadowsView, _compareSampler, _cellsAView,
                    _temporalUniforms, _cellsBView, _linearSampler),
                scatter.CreateBindGroup0(device, _scatterLayout, _fogUniforms, _sceneUniforms, _lights,
                    _clusters, _shadowUniforms, _shadowView, _compareSampler, _glassView, _linearSampler, _skyUniforms,
                    _lightShadowsView, _lightShadowsView, _lightShadowsView, _compareSampler, _cellsBView,
                    _temporalUniforms, _cellsAView, _linearSampler),
            ];
            _integrateGroups =
            [
                integrate.CreateBindGroup0(device, _integrateLayout, _fogUniforms, _cellsAView, _fogView),
                integrate.CreateBindGroup0(device, _integrateLayout, _fogUniforms, _cellsBView, _fogView),
            ];

            Buffer CreateBuffer(BufferUsage usage, int size) =>
                device.CreateBuffer(new BufferDescriptor { Usage = usage, Size = (ulong)size });

            Texture Create3d(TextureUsage usage) => device.CreateTexture(new TextureDescriptor
            {
                Usage = usage, Dimension = TextureDimension.D3, Size = new Extent3D(1, 1, Depth),
                Format = TextureFormat.RGBA16Float, MipLevelCount = 1, SampleCount = 1,
            });
        }

        public void SetGlass(Vector4 rgba)
        {
            byte[] texel =
            [
                (byte)Math.Clamp((int)MathF.Round(rgba.X * 255f), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(rgba.Y * 255f), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(rgba.Z * 255f), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(rgba.W * 255f), 0, 255),
            ];
            _gpu.Queue.WriteTexture(new TexelCopyTextureInfo { Texture = _glassMap }, texel.AsSpan(),
                new TexelCopyBufferLayout { BytesPerRow = 4, RowsPerImage = 1 }, new Extent3D(1, 1, 1));
        }

        public async Task<Vector4[]> RunAsync(FogUniforms uniforms, Vector3 skyLight,
            LightData[] lights, FogScatterShader.TemporalUniforms? temporalOverride = null,
            ShadowUniforms? shadowOverride = null)
        {
            var scene = new SceneUniform
            {
                LightCount = (uint)lights.Length,
                ClusterCounts = new uvec3(1, 1, 1),
                SliceNear = 0.1f,
                SliceFar = 400f,
                ViewportSize = new vec2(1, 1),
            };
            var sky = new SkyAverage { Light = new vec4(skyLight.X, skyLight.Y, skyLight.Z, 0) };
            var shadow = shadowOverride ?? new ShadowUniforms { Enabled = 0, LightIndex = uint.MaxValue };
            var temporal = temporalOverride ?? new FogScatterShader.TemporalUniforms { JitterRef = new Vector3(0.5f) };
            uint mask = lights.Length == 0 ? 0u : (1u << lights.Length) - 1u;
            uint[] clusters = [mask != 0 ? 1u : 0u, mask];

            _gpu.Queue.WriteBuffer(_fogUniforms, 0, new ReadOnlySpan<FogUniforms>(ref uniforms));
            _gpu.Queue.WriteBuffer(_temporalUniforms, 0, new ReadOnlySpan<FogScatterShader.TemporalUniforms>(ref temporal));
            _gpu.Queue.WriteBuffer(_sceneUniforms, 0, new ReadOnlySpan<SceneUniform>(ref scene));
            _gpu.Queue.WriteBuffer(_shadowUniforms, 0, new ReadOnlySpan<ShadowUniforms>(ref shadow));
            _gpu.Queue.WriteBuffer(_skyUniforms, 0, new ReadOnlySpan<SkyAverage>(ref sky));
            if (lights.Length > 0) _gpu.Queue.WriteBuffer(_lights, 0, lights.AsSpan());
            _gpu.Queue.WriteBuffer(_clusters, 0, clusters.AsSpan());

            var slot = _writeSecond ? 1 : 0;
            _writeSecond = !_writeSecond;
            using (var commands = _gpu.Device.CreateCommandEncoder())
            {
                using (var pass = commands.BeginComputePass(new ComputePassDescriptor()))
                {
                    pass.SetPipeline(_scatterPipeline);
                    pass.SetBindGroup(0, _scatterGroups[slot]);
                    pass.DispatchWorkgroups(1, 1, (Depth + 3) / 4);
                    pass.SetPipeline(_integratePipeline);
                    pass.SetBindGroup(0, _integrateGroups[slot]);
                    pass.DispatchWorkgroups(1, 1, 1);
                }

                commands.CopyTextureToBuffer(new TexelCopyTextureInfo { Texture = _fog },
                    new TexelCopyBufferInfo { Buffer = _readback, Layout = new() { BytesPerRow = RowSize, RowsPerImage = 1 } },
                    new Extent3D(1, 1, Depth));
                commands.FinishAndSubmit(_gpu.Queue);
            }

            var texels = await _gpu.ReadAsync<ushort>(_readback);
            var result = new Vector4[Depth];
            var stride = (int)RowSize / sizeof(ushort);
            for (var z = 0; z < Depth; z++)
            {
                var o = z * stride;
                result[z] = new Vector4(
                    (float)BitConverter.UInt16BitsToHalf(texels[o]),
                    (float)BitConverter.UInt16BitsToHalf(texels[o + 1]),
                    (float)BitConverter.UInt16BitsToHalf(texels[o + 2]),
                    (float)BitConverter.UInt16BitsToHalf(texels[o + 3]));
            }

            return result;
        }

        public void Dispose()
        {
            foreach (var group in _scatterGroups) group.Dispose();
            foreach (var group in _integrateGroups) group.Dispose();
            _compareSampler.Dispose();
            _linearSampler.Dispose();
            _lightShadowsView.Dispose();
            _lightShadows.Dispose();
            _glassView.Dispose();
            _glassMap.Dispose();
            _shadowView.Dispose();
            _shadowMap.Dispose();
            _fogView.Dispose();
            _cellsAView.Dispose();
            _cellsBView.Dispose();
            _fog.Dispose();
            _cellsA.Dispose();
            _cellsB.Dispose();
            _readback.Dispose();
            _clusters.Dispose();
            _lights.Dispose();
            _skyUniforms.Dispose();
            _shadowUniforms.Dispose();
            _sceneUniforms.Dispose();
            _temporalUniforms.Dispose();
            _fogUniforms.Dispose();
            _integratePipeline.Dispose();
            _scatterPipeline.Dispose();
            _integrateLayout.Dispose();
            _scatterLayout.Dispose();
        }
    }
}
