using System.Numerics;
using System.Runtime.CompilerServices;
using Client.Renderer.Particles;
using Client.Renderer.PbrRenderer;
using Client.WebGpu;
using Client.Wgsl;
using GlmSharp;
using WebGpuSharp;
using Xunit;
using Buffer = WebGpuSharp.Buffer;
using u32 = uint;
using u64 = ulong;
using i32 = int;
using f32 = float;

namespace Client.Renderer.Tests;

public sealed class ParticleTests
{
    [Fact]
    public async Task Emit_and_simulate_balance_alive_and_dead_counts_until_expiry()
    {
        await using var gpu = await TestGpu.StartAsync();
        const u32 capacity = 256;
        const u32 spawnCount = 40;
        using var harness = new ParticleSimHarness(gpu, capacity);

        var shortLived = new ParticleType(
            ColorStart: Vector4.One,
            ColorEnd: Vector4.One,
            LifeMin: 0.4f,
            LifeMax: 0.4f,
            CollideWithDepth: false,
            LitByScene: false,
            UseFog: false);
        harness.SetType(0, shortLived);

        harness.Step(
            [ParticleEffects.Batch(0, new Vector3(0, 2, -5), Vector3.UnitY, spawnCount, 1f, 2f, 0.3f)],
            deltaTime: 0.1f,
            enableCollision: false);

        var counters = await harness.ReadCountersAsync();
        Assert.Equal(spawnCount, counters[1]); // alive
        Assert.Equal(capacity - spawnCount, counters[4]); // dead

        // Step past the 0.4s lifetime: all particles should expire and return to the dead stack.
        for (var i = 0; i < 6; i++)
            harness.Step([], deltaTime: 0.1f, enableCollision: false);

        counters = await harness.ReadCountersAsync();
        Assert.Equal(0u, counters[1]);
        Assert.Equal(capacity, counters[4]);
    }

    [Fact]
    public async Task Particles_collide_with_depth_buffer_and_come_to_rest_at_surface()
    {
        await using var gpu = await TestGpu.StartAsync();
        const u32 capacity = 128;
        const u32 spawnCount = 16;
        // Camera at (0, 2, 0) looking along -Z; flat depth wall/floor at view depth d = 6 m.
        var camera = new CameraView(
            new Vector3(0, 2, 0),
            Matrix4x4.CreateLookAt(new Vector3(0, 2, 0), new Vector3(0, 2, -10), Vector3.UnitY),
            ReversedProjection.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 100f));
        const f32 wallViewDepth = 6f;
        var wallDepthNdc = camera.ProjectionMatrix.M43 / wallViewDepth - camera.ProjectionMatrix.M33;

        using var harness = new ParticleSimHarness(gpu, capacity, camera, depthFillNdc: wallDepthNdc);
        var debris = new ParticleType(
            ColorStart: Vector4.One,
            ColorEnd: Vector4.One,
            GravityScale: 0f,
            Drag: 0.5f,
            Bounce: 0.4f,
            Friction: 0.4f,
            LifeMin: 5f,
            LifeMax: 5f,
            CollideWithDepth: true,
            LitByScene: false,
            UseFog: false);
        harness.SetType(0, debris);

        // Fire particles straight into the wall at z = -6 (from z = -5.2 with velocity -3 m/s along Z).
        harness.Step(
            [ParticleEffects.Batch(0, new Vector3(0, 2, -5.2f), -Vector3.UnitZ, spawnCount, 3f, 3f, 0.01f)],
            deltaTime: 1f / 60f,
            enableCollision: true);

        for (var i = 0; i < 30; i++)
            harness.Step([], deltaTime: 1f / 60f, enableCollision: true);

        var pool = await harness.ReadParticlesAsync();
        var collidedAndBounced = 0;
        for (var i = 0; i < pool.Length; i++)
        {
            if (pool[i].Lifetime <= 0f) continue;
            // After bouncing off the wall at z = -6 (normal +Z), particles must have reversed velocity (+Z) and stayed in front of z = -6.2.
            Assert.True(pool[i].Position.z > -6.25f, $"Particle penetrated wall: z={pool[i].Position.z}");
            if (pool[i].Velocity.z > 0f && (pool[i].TypeAndFlags >> 16) > 0)
                collidedAndBounced++;
        }

        Assert.Equal((int)spawnCount, collidedAndBounced);
    }

    [Fact]
    public async Task Sub_emitter_spawns_children_on_death_on_gpu()
    {
        await using var gpu = await TestGpu.StartAsync();
        const u32 capacity = 256;
        using var harness = new ParticleSimHarness(gpu, capacity);

        var rocket = new ParticleType(
            ColorStart: Vector4.One,
            ColorEnd: Vector4.One,
            LifeMin: 0.1f,
            LifeMax: 0.1f,
            CollideWithDepth: false,
            LitByScene: false,
            UseFog: false,
            OnDeath: new ParticleSubSpawn(TypeIndex: 1, Count: 12, Speed: 4f, Spread: MathF.PI, RandomHue: 1f));
        var star = new ParticleType(
            ColorStart: Vector4.One,
            ColorEnd: Vector4.One,
            LifeMin: 2f,
            LifeMax: 2f,
            CollideWithDepth: false,
            LitByScene: false,
            UseFog: false);

        harness.SetType(0, rocket);
        harness.SetType(1, star);

        // Spawn 2 rockets; after 0.15s they die and enqueue 2x12 = 24 child stars.
        harness.Step(
            [ParticleEffects.Batch(0, new Vector3(0, 2, -6), Vector3.UnitY, 2, 1f, 1f, 0.1f)],
            deltaTime: 0.05f,
            enableCollision: false);
        harness.Step([], deltaTime: 0.10f, enableCollision: false); // rockets die & write sub-requests
        harness.Step([], deltaTime: 0.05f, enableCollision: false); // sub-emit consumes requests & simulates stars

        var counters = await harness.ReadCountersAsync();
        Assert.Equal(24u, counters[1]);
        Assert.Equal(capacity - 24u, counters[4]);
    }

    private sealed class ParticleSimHarness : IDisposable
    {
        private const u32 DepthSize = 16;
        private const u32 MaxRequests = 1024;
        private const u32 MaxSubCount = 64;

        private readonly TestGpu _gpu;
        private readonly u32 _capacity;
        private readonly CameraView _camera;
        private readonly IParticleEmitShader _emitShader = new ParticleEmitShader();
        private readonly IParticleSimulateShader _simShader = new ParticleSimulateShader();

        private readonly BindGroupLayout _emitLayout, _simPoolLayout, _simSceneLayout;
        private readonly ComputePipeline _emitPipeline, _simPipeline;
        private readonly Buffer _particles, _deadList, _aliveList, _counters, _types, _batches, _requests, _stirs;
        private readonly Buffer _emitBatchU, _emitSubU, _simU, _sceneU, _lights, _clusters, _shadowU, _skyU, _fogU;
        private readonly Texture _depth, _shadowMap, _glassMap, _fogTex;
        private readonly TextureView _depthView, _shadowView, _glassView, _fogView;
        private readonly Sampler _shadowSampler, _linearSampler;
        private readonly BindGroup _emitBatchGroup, _emitSubGroup, _simPoolGroup, _simSceneGroup;

        private u32 _parity;
        private bool _hadSim;
        private u32 _frame;

        public ParticleSimHarness(TestGpu gpu, u32 capacity, CameraView? camera = null, f32 depthFillNdc = 0f)
        {
            _gpu = gpu;
            _capacity = capacity;
            _camera = camera ?? new CameraView(
                Vector3.Zero,
                Matrix4x4.CreateLookAt(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY),
                ReversedProjection.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 100f));

            var device = gpu.Device;
            _emitLayout = _emitShader.CreateBindGroupLayout0(device,
                particlesMinSize: 0, deadListMinSize: 0, countersMinSize: 0, typesMinSize: 0,
                batchesMinSize: 0, requestsMinSize: 0);
            _simPoolLayout = _simShader.CreateBindGroupLayout0(device,
                particlesMinSize: 0, deadListMinSize: 0, aliveListMinSize: 0, countersMinSize: 0,
                typesMinSize: 0, requestsMinSize: 0, stirsMinSize: 0);
            _simSceneLayout = _simShader.CreateBindGroupLayout1(device,
                lightsBufferMinSize: 0, clusterLightsMinSize: 0);

            using (var pl = _emitShader.CreatePipelineLayout(device, _emitLayout))
            using (var mod = _emitShader.CreateShaderModule(device))
                _emitPipeline = device.CreateComputePipelineSync(new ComputePipelineDescriptor
                {
                    Layout = pl, Compute = new ComputeState { Module = mod, EntryPoint = _emitShader.ComputeEntryPoint },
                });

            using (var pl = _simShader.CreatePipelineLayout(device, _simPoolLayout, _simSceneLayout))
            using (var mod = _simShader.CreateShaderModule(device))
                _simPipeline = device.CreateComputePipelineSync(new ComputePipelineDescriptor
                {
                    Layout = pl, Compute = new ComputeState { Module = mod, EntryPoint = _simShader.ComputeEntryPoint },
                });

            _particles = MakeBuf(BufferUsage.Storage | BufferUsage.CopyDst | BufferUsage.CopySrc,
                (u64)capacity * (u64)Unsafe.SizeOf<Particle>());
            _deadList = MakeBuf(BufferUsage.Storage | BufferUsage.CopyDst, (u64)capacity * sizeof(u32));
            _aliveList = MakeBuf(BufferUsage.Storage | BufferUsage.CopyDst, (u64)capacity * sizeof(u32));
            _counters = MakeBuf(BufferUsage.Storage | BufferUsage.CopyDst | BufferUsage.CopySrc, 8 * sizeof(u32));
            _types = MakeBuf(BufferUsage.Storage | BufferUsage.CopyDst,
                (u64)ParticleSystem.MaxTypes * (u64)Unsafe.SizeOf<ParticleTypeGpu>());
            _batches = MakeBuf(BufferUsage.Storage | BufferUsage.CopyDst,
                16 * (u64)Unsafe.SizeOf<ParticleEmitBatch>());
            _requests = MakeBuf(BufferUsage.Storage | BufferUsage.CopyDst,
                (u64)(2 * MaxRequests) * (u64)Unsafe.SizeOf<ParticleSubRequest>());
            _stirs = MakeBuf(BufferUsage.Storage | BufferUsage.CopyDst, (u64)Unsafe.SizeOf<ParticleStirImpulse>());

            _emitBatchU = MakeBuf(BufferUsage.Uniform | BufferUsage.CopyDst, (u64)Unsafe.SizeOf<ParticleEmitUniforms>());
            _emitSubU = MakeBuf(BufferUsage.Uniform | BufferUsage.CopyDst, (u64)Unsafe.SizeOf<ParticleEmitUniforms>());
            _simU = MakeBuf(BufferUsage.Uniform | BufferUsage.CopyDst, (u64)Unsafe.SizeOf<ParticleSimUniforms>());
            _sceneU = MakeBuf(BufferUsage.Uniform | BufferUsage.CopyDst, (u64)Unsafe.SizeOf<SceneUniform>());
            _lights = MakeBuf(BufferUsage.Storage | BufferUsage.CopyDst, (u64)Unsafe.SizeOf<LightData>());
            _clusters = MakeBuf(BufferUsage.Storage | BufferUsage.CopyDst, 16);
            _shadowU = MakeBuf(BufferUsage.Uniform | BufferUsage.CopyDst, (u64)Unsafe.SizeOf<ShadowUniforms>());
            _skyU = MakeBuf(BufferUsage.Uniform | BufferUsage.CopyDst, (u64)Unsafe.SizeOf<SkyAverage>());
            _fogU = MakeBuf(BufferUsage.Uniform | BufferUsage.CopyDst, (u64)Unsafe.SizeOf<FogUniforms>());

            var dead = new u32[capacity];
            for (u32 i = 0; i < capacity; i++) dead[i] = i;
            gpu.Queue.WriteBuffer(_deadList, 0, (ReadOnlySpan<u32>)dead);
            ReadOnlySpan<u32> initCounters = [6u, 0u, 0u, 0u, capacity, 0u, 0u, 0u];
            gpu.Queue.WriteBuffer(_counters, 0, initCounters);

            var scene = new SceneUniform
            {
                ViewRef = _camera.ViewMatrix,
                ProjectionRef = _camera.ProjectionMatrix,
                CameraPositionRef = _camera.Position,
                ClusterCounts = new uvec3(1, 1, 1),
                SliceNear = 0.1f,
                SliceFar = 100f,
                ViewportSize = new vec2(DepthSize, DepthSize),
            };
            gpu.Queue.WriteBuffer(_sceneU, 0, new ReadOnlySpan<SceneUniform>(ref scene));

            _depth = device.CreateTexture(new TextureDescriptor
            {
                Usage = TextureUsage.TextureBinding | TextureUsage.RenderAttachment,
                Dimension = TextureDimension.D2,
                Size = new Extent3D(DepthSize, DepthSize, 1),
                Format = TextureFormat.Depth32Float,
                MipLevelCount = 1,
                SampleCount = 1,
            });
            _depthView = _depth.CreateView(new TextureViewDescriptor
            {
                Format = TextureFormat.Depth32Float,
                Dimension = TextureViewDimension.D2,
                Aspect = TextureAspect.DepthOnly,
                MipLevelCount = 1,
                ArrayLayerCount = 1,
            });

            // Clear depth texture to depthFillNdc using a render pass.
            using (var enc = device.CreateCommandEncoder())
            {
                using (enc.BeginRenderPass(new RenderPassDescriptor
                       {
                           ColorAttachments = [],
                           DepthStencilAttachment = new RenderPassDepthStencilAttachment
                           {
                               View = _depthView,
                               DepthLoadOp = LoadOp.Clear,
                               DepthStoreOp = StoreOp.Store,
                               DepthClearValue = depthFillNdc,
                               StencilReadOnly = true,
                           },
                       })) { }

                enc.FinishAndSubmit(gpu.Queue);
            }

            _shadowMap = device.CreateTexture(new TextureDescriptor
            {
                Usage = TextureUsage.TextureBinding,
                Dimension = TextureDimension.D2,
                Size = new Extent3D(1, 1, 1),
                Format = TextureFormat.Depth32Float,
                MipLevelCount = 1,
                SampleCount = 1,
            });
            _shadowView = _shadowMap.CreateView(new TextureViewDescriptor
            {
                Format = TextureFormat.Depth32Float,
                Dimension = TextureViewDimension.D2Array,
                Aspect = TextureAspect.DepthOnly,
                MipLevelCount = 1,
                ArrayLayerCount = 1,
            });
            _glassMap = device.CreateTexture(new TextureDescriptor
            {
                Usage = TextureUsage.TextureBinding,
                Dimension = TextureDimension.D2,
                Size = new Extent3D(1, 1, 1),
                Format = TextureFormat.RGBA16Float,
                MipLevelCount = 1,
                SampleCount = 1,
            });
            _glassView = _glassMap.CreateView(new TextureViewDescriptor
            {
                Format = TextureFormat.RGBA16Float,
                Dimension = TextureViewDimension.D2Array,
                MipLevelCount = 1,
                ArrayLayerCount = 1,
            });
            _fogTex = device.CreateTexture(new TextureDescriptor
            {
                Usage = TextureUsage.TextureBinding,
                Dimension = TextureDimension.D3,
                Size = new Extent3D(1, 1, 1),
                Format = TextureFormat.RGBA16Float,
                MipLevelCount = 1,
                SampleCount = 1,
            });
            _fogView = _fogTex.CreateView();
            _shadowSampler = device.CreateSampler(new SamplerDescriptor { Compare = CompareFunction.Less })!;
            _linearSampler = device.CreateSampler(new SamplerDescriptor
                { MagFilter = FilterMode.Linear, MinFilter = FilterMode.Linear })!;

            _emitBatchGroup = _emitShader.CreateBindGroup0(device, _emitLayout,
                _emitBatchU, _particles, _deadList, _counters, _types, _batches, _requests);
            _emitSubGroup = _emitShader.CreateBindGroup0(device, _emitLayout,
                _emitSubU, _particles, _deadList, _counters, _types, _batches, _requests);
            _simPoolGroup = _simShader.CreateBindGroup0(device, _simPoolLayout,
                _simU, _particles, _deadList, _aliveList, _counters, _types, _requests, _stirs);
            _simSceneGroup = _simShader.CreateBindGroup1(device, _simSceneLayout,
                _sceneU, _depthView, _lights, _clusters, _shadowU, _shadowView, _shadowSampler,
                _glassView, _linearSampler, _skyU, _fogU, _fogView, _linearSampler);

            Buffer MakeBuf(BufferUsage usage, u64 size) => device.CreateBuffer(new BufferDescriptor
            {
                Usage = usage,
                Size = (size + 15) / 16 * 16,
            });
        }

        public void SetType(i32 index, ParticleType type)
        {
            var gpuType = type.ToGpu();
            _gpu.Queue.WriteBuffer(_types, (u64)index * (u64)Unsafe.SizeOf<ParticleTypeGpu>(),
                new ReadOnlySpan<ParticleTypeGpu>(ref gpuType));
        }

        public void Step(ParticleEmitBatch[] batches, f32 deltaTime, bool enableCollision)
        {
            u32 totalThreads = 0;
            for (var i = 0; i < batches.Length; i++)
            {
                batches[i].FirstThread = totalThreads;
                batches[i].Seed = unchecked((u32)(i + 1) * 2654435761u + _frame);
                totalThreads += batches[i].Count;
            }

            if (batches.Length > 0)
                _gpu.Queue.WriteBuffer(_batches, 0, (ReadOnlySpan<ParticleEmitBatch>)batches);

            var readP = _parity;
            var writeP = 1u - readP;
            var seed = unchecked(++_frame * 747796405u + 2891336453u);

            if (totalThreads > 0)
            {
                var u = new ParticleEmitUniforms
                {
                    Mode = 0, BatchCount = (u32)batches.Length, TotalThreads = totalThreads,
                    MaxParticles = _capacity, RequestReadOffset = readP * MaxRequests,
                    RequestCountIndex = 5u + readP, MaxRequests = MaxRequests, FrameSeed = seed,
                };
                _gpu.Queue.WriteBuffer(_emitBatchU, 0, new ReadOnlySpan<ParticleEmitUniforms>(ref u));
            }

            if (_hadSim)
            {
                var u = new ParticleEmitUniforms
                {
                    Mode = 1, BatchCount = 0, TotalThreads = MaxRequests * MaxSubCount,
                    MaxParticles = _capacity, RequestReadOffset = readP * MaxRequests,
                    RequestCountIndex = 5u + readP, MaxRequests = MaxRequests, FrameSeed = seed ^ 0xA5A5A5A5u,
                };
                _gpu.Queue.WriteBuffer(_emitSubU, 0, new ReadOnlySpan<ParticleEmitUniforms>(ref u));
            }

            Matrix4x4.Invert(_camera.ViewProjectionMatrix, out var invVp);
            var sim = new ParticleSimUniforms
            {
                ViewProjectionRef = _camera.ViewProjectionMatrix,
                InvViewProjectionRef = invVp,
                Gravity = new vec3(0, -9.81f, 0),
                DeltaTime = deltaTime,
                Wind = vec3.Zero,
                Time = _frame * deltaTime,
                CameraRight = new vec3(1, 0, 0),
                MaxParticles = _capacity,
                CameraUp = new vec3(0, 1, 0),
                Flags = (enableCollision ? 1u : 0u) | 2u,
                ToSun = new vec3(0, 1, 0),
                DepthScale = _camera.ProjectionMatrix.M43,
                SunColor = vec3.Ones,
                DepthOffset = _camera.ProjectionMatrix.M33,
                DepthWidth = DepthSize,
                DepthHeight = DepthSize,
                RequestWriteOffset = writeP * MaxRequests,
                MaxRequests = MaxRequests,
                StirCount = 0,
                RequestCountWriteIndex = 5u + writeP,
                FrameSeed = seed,
            };
            _gpu.Queue.WriteBuffer(_simU, 0, new ReadOnlySpan<ParticleSimUniforms>(ref sim));

            using var enc = _gpu.Device.CreateCommandEncoder();
            enc.ClearBuffer(_counters, sizeof(u32), sizeof(u32));
            enc.ClearBuffer(_counters, (u64)(5u + writeP) * sizeof(u32), sizeof(u32));
            using (var pass = enc.BeginComputePass(new ComputePassDescriptor()))
            {
                if (totalThreads > 0)
                {
                    pass.SetPipeline(_emitPipeline);
                    pass.SetBindGroup(0, _emitBatchGroup);
                    pass.DispatchWorkgroups((totalThreads + 63) / 64, 1, 1);
                }

                if (_hadSim)
                {
                    pass.SetPipeline(_emitPipeline);
                    pass.SetBindGroup(0, _emitSubGroup);
                    pass.DispatchWorkgroups((MaxRequests * MaxSubCount + 63) / 64, 1, 1);
                }

                pass.SetPipeline(_simPipeline);
                pass.SetBindGroup(0, _simPoolGroup);
                pass.SetBindGroup(1, _simSceneGroup);
                pass.DispatchWorkgroups((_capacity + 63) / 64, 1, 1);
            }

            enc.FinishAndSubmit(_gpu.Queue);
            _parity = writeP;
            _hadSim = true;
        }

        public Task<u32[]> ReadCountersAsync() => _gpu.ReadAsync<u32>(_counters);
        public Task<Particle[]> ReadParticlesAsync() => _gpu.ReadAsync<Particle>(_particles);

        public void Dispose()
        {
            _emitBatchGroup.Dispose();
            _emitSubGroup.Dispose();
            _simPoolGroup.Dispose();
            _simSceneGroup.Dispose();
            _emitPipeline.Dispose();
            _simPipeline.Dispose();
            _emitLayout.Dispose();
            _simPoolLayout.Dispose();
            _simSceneLayout.Dispose();
            _particles.Dispose();
            _deadList.Dispose();
            _aliveList.Dispose();
            _counters.Dispose();
            _types.Dispose();
            _batches.Dispose();
            _requests.Dispose();
            _stirs.Dispose();
            _emitBatchU.Dispose();
            _emitSubU.Dispose();
            _simU.Dispose();
            _sceneU.Dispose();
            _lights.Dispose();
            _clusters.Dispose();
            _shadowU.Dispose();
            _skyU.Dispose();
            _fogU.Dispose();
            _depthView.Dispose();
            _depth.Dispose();
            _shadowView.Dispose();
            _shadowMap.Dispose();
            _glassView.Dispose();
            _glassMap.Dispose();
            _fogView.Dispose();
            _fogTex.Dispose();
            _shadowSampler.Dispose();
            _linearSampler.Dispose();
        }
    }
}
