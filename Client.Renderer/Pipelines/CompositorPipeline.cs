using System.Runtime.InteropServices;
using Client.Wgsl;
using Client.WebGpu.SilkBridge;
using Silk.NET.WebGPU;
using Silk.NET.WebGPU.Safe;
using Safe = Silk.NET.WebGPU.Safe;
using static Client.Wgsl.CompositorShader;

namespace Client.Renderer.Pipelines
{
    public class CompositorPipeline : IDisposable
    {
        private readonly RendererApi _api;
        private readonly RenderPipelinePtr _pipeline;
        private readonly BindGroupLayoutPtr _textureBindGroupLayout;
        private readonly BufferPtr _uniformBuffer;
        private readonly ICompositorShader _shader;

        private BindGroupPtr? _textureBindGroup;

        private CompositorPipeline(RendererApi api, RenderPipelinePtr pipeline,
            BindGroupLayoutPtr textureBindGroupLayout,
            BufferPtr uniformBuffer, ICompositorShader shader)
        {
            _api = api;
            _pipeline = pipeline;
            _textureBindGroupLayout = textureBindGroupLayout;
            _uniformBuffer = uniformBuffer;
            _shader = shader;
        }

        public static CompositorPipeline Create(RendererApi api, ICompositorShader shader,
            TextureFormat outputTextureFormat)
        {
            var device = api.Device;
            var uniformBuffer = device.CreateBuffer(BufferUsage.CopyDst | BufferUsage.Uniform,
                (u64)Marshal.SizeOf<Uniforms>());

            var textureBindGroupLayout = shader.CreateBindGroupLayout0(device);

            var pipelineLayout = shader.CreatePipelineLayout(device, textureBindGroupLayout);

            var module = shader.CreateShaderModule(api.Device, pipelineLayout);
            if (!api.DoShaderValidation(module))
            {
                api._logger.LogError("Shader module validation failed for shader {ShaderName}", shader.GetType().Name);
                throw new InvalidOperationException($"Shader module validation failed for shader {shader.GetType().Name}");
            }

            var pipeline = device.CreateRenderPipeline(
                pipelineLayout,
                vertex: new Safe.VertexState
                {
                    Buffers = [],
                    EntryPoint = shader.VertexEntryPoint,
                    Constants = [],
                    Module = module
                },
                primitive: new Safe.PrimitiveState
                {
                    CullMode = CullMode.Back,
                    FrontFace = FrontFace.Ccw,
                    StripIndexFormat = IndexFormat.Undefined,
                    Topology = PrimitiveTopology.TriangleList
                },
                depthStencil: null,
                multisample: new MultisampleState
                {
                    Count = 1,
                    Mask = u32.MaxValue
                },
                fragment: new Safe.FragmentState
                {
                    Constants = [],
                    EntryPoint = shader.FragmentEntryPoint,
                    Module = module,
                    Targets =
                    [
                        new Safe.ColorTargetState(outputTextureFormat,
                            blendState: null, ColorWriteMask.All)
                    ]
                },
                label: "CompositorPipeline"
            );

            module.Release();
            pipelineLayout.Release();
            return new CompositorPipeline(api, pipeline, textureBindGroupLayout, uniformBuffer, shader);
        }

        public void Apply(QueuePtr queue, TextureViewPtr inColor, TextureViewPtr inDepth, TextureViewPtr output,
            TextureViewPtr inAccum, TextureViewPtr inReveal, TextureViewPtr inOverlay)
        {
            _textureBindGroup?.Release();

            var uniforms = new Uniforms
            {
                Gamma = 1
            };

            queue.WriteBuffer(_uniformBuffer, 0, new ReadOnlySpan<Uniforms>(ref uniforms));
            _textureBindGroup =
                _shader.CreateBindGroup0(_api.Device, _textureBindGroupLayout, _uniformBuffer, inColor, inDepth,
                    inAccum, inReveal, inOverlay);

            using var commands = _api.Device.EncodeCommands("CompositorPass");
            using (var pass = commands.BeginRenderPass([
                new Safe.RenderPassColorAttachment(view: output, null, loadOp: LoadOp.Load, storeOp: StoreOp.Store,
                    clearValue: default)
            ], timestampWrites: null, depthStencilAttachment: null, occlusionQuerySet: null, label: "CompositorPass"))
            {
                pass.Encoder.SetPipeline(_pipeline);
                pass.Encoder.SetBindGroup(0, _textureBindGroup.Value, dynamicOffsets: null);
                pass.Encoder.Draw(3, 1, 0, 0);
            }

            commands.Submit(queue);
        }

        public void Dispose()
        {
            _textureBindGroup?.Release();
            _pipeline.Release();
            _textureBindGroupLayout.Release();
            _uniformBuffer.Destroy();
        }

        public bool IsUpToDate(ICompositorShader compositor) => _shader == compositor;
    }
}
