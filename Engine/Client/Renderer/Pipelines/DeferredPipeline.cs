using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using WebGpuSharp;
using static Engine.Client.Renderer.Wgsl.DeferredShader;
using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.Renderer.Pipelines;

public class DeferredPipeline : IDisposable
{
    private readonly ResourceManager _loader;
    private readonly RenderPipeline _pipeline;
    private readonly BindGroupLayout _textureBindGroupLayout;
    private readonly Buffer _uniformBuffer;
    private readonly IDeferredShader _shader;
    private readonly Sampler _sampler;

    private BindGroup? _textureBindGroup;
    private (Buffer Lights, u64 LightsSize, TextureView Albedo, TextureView Normal, TextureView Depth)? _bindGroupKey;

    private DeferredPipeline(ResourceManager loader, RenderPipeline pipeline, BindGroupLayout textureBindGroupLayout,
        Sampler sampler, Buffer uniformBuffer, IDeferredShader shader)
    {
        _loader = loader;
        _pipeline = pipeline;
        _textureBindGroupLayout = textureBindGroupLayout;
        _sampler = sampler;
        _uniformBuffer = uniformBuffer;
        _shader = shader;
    }

    public static DeferredPipeline Create(ResourceManager loader, IDeferredShader shader,
        TextureFormat lightTextureFormat)
    {
        var device = loader.Gpu.Device;
        var uniformBuffer = device.CreateBuffer(new BufferDescriptor
        {
            Label = "Deferred Uniforms",
            Usage = BufferUsage.CopyDst | BufferUsage.Uniform,
            Size = (u64)Marshal.SizeOf<Uniforms>(),
        });

        var sampler = device.CreateSampler(new SamplerDescriptor
        {
            AddressModeU = AddressMode.ClampToEdge,
            AddressModeV = AddressMode.ClampToEdge,
            AddressModeW = AddressMode.ClampToEdge,
            MagFilter = FilterMode.Nearest,
            MinFilter = FilterMode.Nearest,
            MipmapFilter = MipmapFilterMode.Nearest,
            LodMinClamp = 0,
            LodMaxClamp = 1,
        }) ?? throw new InvalidOperationException("Dawn could not create the deferred sampler.");

        var textureBindGroupLayout = shader.CreateBindGroupLayout0(device, lightsBufferMinSize: 0);
        using var pipelineLayout = shader.CreatePipelineLayout(device, textureBindGroupLayout);
        using var module = shader.CreateShaderModule(device);

        var pipeline = device.CreateRenderPipelineSync(new RenderPipelineDescriptor
        {
            Label = "DeferredPipeline",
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
                Targets =
                [
                    new ColorTargetState
                    {
                        Format = lightTextureFormat,
                        Blend = new BlendState
                        {
                            Color = new BlendComponent
                            {
                                Operation = BlendOperation.Add, SrcFactor = BlendFactor.One,
                                DstFactor = BlendFactor.One
                            },
                            Alpha = new BlendComponent
                            {
                                Operation = BlendOperation.Add, SrcFactor = BlendFactor.One,
                                DstFactor = BlendFactor.Zero
                            },
                        },
                        WriteMask = ColorWriteMask.All
                    }
                ]
            }
        });

        return new DeferredPipeline(loader, pipeline, textureBindGroupLayout, sampler, uniformBuffer, shader);
    }

    public void Apply(Queue queue, TextureView inAlbedo, TextureView inNormal,
        TextureView inDepth, TextureView output,
        Matrix4x4 inverseViewProjection, Buffer lightsBuf, u32 lightCount)
    {
        var uniforms = new Uniforms
        {
            InverseViewProjectionRef = inverseViewProjection,
            LightCount = lightCount
        };

        queue.WriteBuffer(_uniformBuffer, 0, new ReadOnlySpan<Uniforms>(ref uniforms));

        var lightsSize = (u64)Marshal.SizeOf<DeferredShader.LightData>() * lightCount;
        var key = (lightsBuf, lightsSize, inAlbedo, inNormal, inDepth);
        if (_textureBindGroup is null || _bindGroupKey != key)
        {
            if (_textureBindGroup is not null) _loader.Retire(_textureBindGroup);
            _textureBindGroup = _shader.CreateBindGroup0(_loader.Gpu.Device, _textureBindGroupLayout,
                _uniformBuffer, lightsBuf,
                inAlbedo, inNormal, inDepth,
                lightsBufferSize: lightsSize);
            _bindGroupKey = key;
        }

        using var commands = _loader.Gpu.Device.CreateCommandEncoder(new CommandEncoderDescriptor
        {
            Label = "DeferredPipeline"
        });
        using (var pass = commands.BeginRenderPass(new RenderPassDescriptor
               {
                   Label = "DeferredPipeline",
                   ColorAttachments =
                   [
                       new RenderPassColorAttachment { View = output, LoadOp = LoadOp.Load, StoreOp = StoreOp.Store }
                   ],
               }))
        {
            pass.SetPipeline(_pipeline);
            pass.SetBindGroup(0, _textureBindGroup);
            pass.Draw(6, 1, 0, 0);
        }

        commands.FinishAndSubmit(queue);
    }

    public void Dispose()
    {
        if (_textureBindGroup is not null) _loader.Retire(_textureBindGroup);
        _bindGroupKey = null;
        _loader.Retire(_pipeline);
        _loader.Retire(_textureBindGroupLayout);
        _loader.Retire(_uniformBuffer);
        _loader.Retire(_sampler);
    }

    public bool IsUpToDate(IDeferredShader deferred) => _shader == deferred;
}
