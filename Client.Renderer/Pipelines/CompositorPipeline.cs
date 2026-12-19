using System.Runtime.InteropServices;
using Client.Renderer.Resources;
using Client.WebGpu;
using Client.Wgsl;
using WebGpuSharp;
using static Client.Wgsl.CompositorShader;
using Buffer = WebGpuSharp.Buffer;

namespace Client.Renderer.Pipelines
{
    internal sealed class CompositorPipeline : IDisposable
    {
        private readonly ResourceManager _loader;
        private readonly RenderPipeline _pipeline;
        private readonly BindGroupLayout _textureBindGroupLayout;
        private readonly Buffer _uniformBuffer;
        private readonly ICompositorShader _shader;

        private BindGroup? _textureBindGroup;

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

        /// <param name="inColor">Lit scene in linear light, premultiplied by coverage.</param>
        /// <param name="background">What lies behind the scene; only its exposure and tone mapper are filled in here.</param>
        public void Apply(Queue queue, ColorGrading grading, Uniforms background, SkyPipeline sky, TextureView inColor, TextureView output,
            TextureView inAccum, TextureView inReveal, TextureView inOverlay, PassTimestampWrites? timestamps)
        {
            if (_textureBindGroup is not null) _loader.Retire(_textureBindGroup);

            var uniforms = background with
            {
                Exposure = grading.Exposure,
                ToneMapper = (u32)grading.ToneMapper,
            };

            queue.WriteBuffer(_uniformBuffer, 0, new ReadOnlySpan<Uniforms>(ref uniforms));
            _textureBindGroup =
                _shader.CreateBindGroup0(_loader.Gpu.Device, _textureBindGroupLayout, _uniformBuffer, inColor,
                    inAccum, inReveal, inOverlay, sky.View, sky.Sampler);

            using var commands = _loader.Gpu.Device.CreateCommandEncoder(new CommandEncoderDescriptor
            {
                Label = "CompositorPass"
            });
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

            commands.FinishAndSubmit(queue);
        }

        public void Dispose()
        {
            if (_textureBindGroup is not null) _loader.Retire(_textureBindGroup);
            _loader.Retire(_pipeline);
            _loader.Retire(_textureBindGroupLayout);
            _loader.Retire(_uniformBuffer);
        }

        public bool IsUpToDate(ICompositorShader compositor) => _shader == compositor;
    }
}
