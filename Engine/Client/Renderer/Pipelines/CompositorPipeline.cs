using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using WebGpuSharp;
using static Engine.Client.Renderer.Wgsl.CompositorShader;
using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.Renderer.Pipelines
{
    internal sealed class CompositorPipeline : IDisposable
    {
        private readonly ResourceManager _loader;
        private readonly RenderPipeline _pipeline;
        private readonly BindGroupLayout _textureBindGroupLayout;
        private readonly Buffer _uniformBuffer;
        private readonly ICompositorShader _shader;

        private BindGroup? _textureBindGroup;
        private (TextureView Scene, TextureView Bloom, Sampler Sampler, TextureView Overlay)? _bindGroupKey;

        private CompositorPipeline(ResourceManager loader, RenderPipeline pipeline,
            BindGroupLayout textureBindGroupLayout,
            Buffer uniformBuffer, ICompositorShader shader)
        {
            _loader = loader;
            _pipeline = pipeline;
            _textureBindGroupLayout = textureBindGroupLayout;
            _uniformBuffer = uniformBuffer;
            _shader = shader;
        }

        public static CompositorPipeline Create(ResourceManager loader, ICompositorShader shader,
            TextureFormat outputTextureFormat)
        {
            var device = loader.Gpu.Device;
            var uniformBuffer = device.CreateBuffer(new BufferDescriptor
            {
                Label = "Compositor Uniforms",
                Usage = BufferUsage.CopyDst | BufferUsage.Uniform,
                Size = (u64)Marshal.SizeOf<Uniforms>(),
            });

            var textureBindGroupLayout = shader.CreateBindGroupLayout0(device);
            using var pipelineLayout = shader.CreatePipelineLayout(device, textureBindGroupLayout);
            using var module = shader.CreateShaderModule(device);

            var pipeline = device.CreateRenderPipelineSync(new RenderPipelineDescriptor
            {
                Label = "CompositorPipeline",
                Layout = pipelineLayout,
                Vertex = new VertexState
                {
                    Module = module,
                    EntryPoint = shader.VertexEntryPoint,
                },
                Primitive = new PrimitiveState
                {
                    CullMode = CullMode.Back,
                    FrontFace = FrontFace.CCW,
                    StripIndexFormat = IndexFormat.Undefined,
                    Topology = PrimitiveTopology.TriangleList
                },
                Fragment = new FragmentState
                {
                    Module = module,
                    EntryPoint = shader.FragmentEntryPoint,
                    Targets = [new ColorTargetState { Format = outputTextureFormat, WriteMask = ColorWriteMask.All }]
                },
            });

            return new CompositorPipeline(loader, pipeline, textureBindGroupLayout, uniformBuffer, shader);
        }

        /// <summary>How often the grain changes; faster than film looks like flicker at high frame rates.</summary>
        private const f32 GrainPerSecond = 24;

        /// <param name="time">In seconds, for the grain to move.</param>
        /// <param name="scene">In linear light with the exposure applied, premultiplied by coverage.</param>
        /// <param name="bloom">The blurred scene, of any size.</param>
        public void Apply(CommandEncoder commands, Queue queue, ColorGrading grading, CameraLook look, f32 time, f32 bloomStrength,
            TextureView scene, TextureView bloom, Sampler bloomSampler, TextureView overlay, TextureView output,
            PassTimestampWrites? timestamps)
        {
            var balance = grading.WhiteBalance;
            var uniforms = new Uniforms
            {
                ToneMapper = (u32)grading.ToneMapper,
                BloomStrength = bloomStrength,
                Contrast = grading.Contrast,
                Saturation = grading.Saturation,
                WhiteBalance = new GlmSharp.vec4(balance.X, balance.Y, balance.Z, 0),
                Vignette = Math.Clamp(look.Vignette, 0, 0.95f),
                Fringe = look.Fringe,
                Sharpness = look.Sharpness,
                Grain = look.Grain,
                Softness = Math.Clamp(look.Softness, 0, 1),
                GrainSeed = (u32)(i32)(time * GrainPerSecond),
                BlackPoint = Math.Clamp(grading.BlackPoint, -0.9f, 0.9f),
            };

            queue.WriteBuffer(_uniformBuffer, 0, new ReadOnlySpan<Uniforms>(ref uniforms));
            var key = (scene, bloom, bloomSampler, overlay);
            if (_textureBindGroup is null || _bindGroupKey != key)
            {
                if (_textureBindGroup is not null) _loader.Retire(_textureBindGroup);
                _textureBindGroup = _shader.CreateBindGroup0(_loader.Gpu.Device, _textureBindGroupLayout,
                    _uniformBuffer, scene, bloom, bloomSampler, overlay);
                _bindGroupKey = key;
            }

            using (var pass = commands.BeginRenderPass(new RenderPassDescriptor
                   {
                       Label = "CompositorPass",
                       ColorAttachments =
                       [
                           new RenderPassColorAttachment { View = output, LoadOp = LoadOp.Load, StoreOp = StoreOp.Store }
                       ],
                       TimestampWrites = timestamps,
                   }))
            {
                pass.SetPipeline(_pipeline);
                pass.SetBindGroup(0, _textureBindGroup);
                pass.Draw(3, 1, 0, 0);
            }
        }

        public void Dispose()
        {
            if (_textureBindGroup is not null) _loader.Retire(_textureBindGroup);
            _bindGroupKey = null;
            _loader.Retire(_pipeline);
            _loader.Retire(_textureBindGroupLayout);
            _loader.Retire(_uniformBuffer);
        }

        public bool IsUpToDate(ICompositorShader compositor) => _shader == compositor;
    }
}
