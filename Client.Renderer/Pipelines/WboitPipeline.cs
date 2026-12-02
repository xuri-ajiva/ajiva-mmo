using Client.Renderer.PbrRenderer;
using Client.Renderer.Resources;
using Client.Renderer.VirtualFramebuffers;
using Client.Wgsl;
using WebGpuSharp;

namespace Client.Renderer.Pipelines;

using static WboitAccumShader;

public class WboitPipeline(
    ResourceManager loader,
    RenderPipeline pipeline,
    Sampler defaultSampler,
    AjivaBuffer<SceneUniform> sceneUniformBuffer,
    BindGroupLayout modelBindGroupLayout,
    BindGroup sceneBindGroup,
    IWboitAccumShader shader,
    GBuffer gbuffer) : IDisposable
{
    private readonly ResourceManager _loader = loader;

    public static WboitPipeline Create(ResourceManager loader, IWboitAccumShader shader, GBuffer gbuffer)
    {
        var device = loader.Gpu.Device;
        using var accumScene = shader.CreateBindGroupLayout0(device);
        var accumModel = shader.CreateBindGroupLayout1(device);
        using var pipelineLayout = shader.CreatePipelineLayout(device, accumScene, accumModel);

        var defaultSampler = device.CreateSampler(new SamplerDescriptor
        {
            Label = "WBOIT Default Sampler",
            AddressModeU = AddressMode.ClampToEdge,
            AddressModeV = AddressMode.ClampToEdge,
            AddressModeW = AddressMode.ClampToEdge,
            MagFilter = FilterMode.Linear,
            MinFilter = FilterMode.Linear,
            MipmapFilter = MipmapFilterMode.Nearest,
            LodMinClamp = 0,
            LodMaxClamp = 1,
        }) ?? throw new InvalidOperationException("Dawn could not create the WBOIT sampler.");

        var sceneUniformBuffer =
            loader.CreateBuffer<SceneUniform>(BufferUsage.Uniform | BufferUsage.CopyDst, 1, "WBOIT SceneUniformBuffer");

        var sceneBindGroup = shader.CreateBindGroup0(device, accumScene, sceneUniformBuffer.Buffer);
        using var module = shader.CreateShaderModule(device);

        var pipeline = device.CreateRenderPipelineSync(new RenderPipelineDescriptor
        {
            Label = "WBOIT_AccumulationPipeline",
            Layout = pipelineLayout,
            Vertex = new VertexState
            {
                Module = module,
                EntryPoint = shader.VertexEntryPoint,
                Buffers = shader.GetVertexBufferLayout(VertexStepMode.Vertex, VertexStepMode.Instance)
            },
            Primitive = new PrimitiveState
            {
                Topology = PrimitiveTopology.TriangleList,
                FrontFace = FrontFace.CCW,
                CullMode = CullMode.None,
            },
            DepthStencil = new DepthStencilState
            {
                Format = gbuffer.DepthStencilFormat,
                DepthCompare = CompareFunction.LessEqual,
                DepthWriteEnabled = OptionalBool.False,
                StencilFront = new StencilFaceState { Compare = CompareFunction.Always },
                StencilBack = new StencilFaceState { Compare = CompareFunction.Always },
                DepthBias = 0,
                DepthBiasClamp = 0,
                DepthBiasSlopeScale = 0,
            },
            Fragment = new FragmentState
            {
                Module = module,
                EntryPoint = shader.FragmentEntryPoint, // "fs_main"
                Targets =
                    shader.ColorTarget(
                        // Target 0: Accumulation Buffer (Additive Blending)
                        new ColorTargetState
                        {
                            Format = gbuffer.AccumChannelFormat,
                            Blend = new BlendState
                            {
                                Color = new BlendComponent
                                {
                                    SrcFactor = BlendFactor.One, DstFactor = BlendFactor.One,
                                    Operation = BlendOperation.Add
                                },
                                Alpha = new BlendComponent
                                {
                                    SrcFactor = BlendFactor.One, DstFactor = BlendFactor.One,
                                    Operation = BlendOperation.Add
                                }
                            },
                            WriteMask = ColorWriteMask.All
                        },
                        // Target 1: Revealage Buffer (Multiplicative Blending Dst = Dst * (1 - Src))
                        new ColorTargetState
                        {
                            Format = gbuffer.RevealChannelFormat,
                            Blend = new BlendState
                            {
                                Color = new BlendComponent
                                {
                                    SrcFactor = BlendFactor.Zero, DstFactor = BlendFactor.OneMinusSrc,
                                    Operation = BlendOperation.Add
                                },
                                Alpha = new BlendComponent
                                {
                                    SrcFactor = BlendFactor.Zero, DstFactor = BlendFactor.One,
                                    Operation = BlendOperation.Add
                                }
                            },
                            WriteMask = ColorWriteMask.Red // Only need to write to Red channel (as per shader)
                        },
                        // Target 2: Object and Instance ID Buffer (read only)
                        new ColorTargetState
                        {
                            Format = gbuffer.ObjectAndInstanceIdFormat,
                            WriteMask = ColorWriteMask.None
                        }
                    )
            }
        });

        return new WboitPipeline(loader, pipeline, defaultSampler, sceneUniformBuffer, accumModel, sceneBindGroup,
            shader, gbuffer);
    }

    public void RecreateBindGroup(OitInstancedMeshBuffer buffer)
    {
        var targetHash = new HashCode();
        targetHash.Add(modelBindGroupLayout);
        targetHash.Add(buffer.UniformBuffer.Version);
        targetHash.Add(buffer.AlbedoTexture.Version);
        targetHash.Add(buffer.UniformBuffer.Version);

        if (buffer.ModelBindGroupHash == targetHash.ToHashCode())
            return;
        buffer.ModelBindGroupHash = targetHash.ToHashCode();

        if (buffer.ModelBindGroup is not null) _loader.Retire(buffer.ModelBindGroup);
        buffer.ModelBindGroup = shader.CreateBindGroup1(_loader.Gpu.Device, modelBindGroupLayout,
            buffer.UniformBuffer.Buffer, defaultSampler, buffer.AlbedoTexture.View,
            buffer.UniformBuffer.OffsetBytes, buffer.UniformBuffer.Size);
    }

    public void WriteUniformBuffer(Queue queue, SceneUniform sceneUniform)
    {
        queue.WriteBuffer(sceneUniformBuffer.Buffer, sceneUniformBuffer.OffsetBytes,
            new ReadOnlySpan<SceneUniform>(ref sceneUniform));
    }

    /// <summary>Begins the accumulation pass, or returns false while the G-buffer has no size.</summary>
    internal bool TryBeginRenderPass(CommandEncoder commands, out RenderPassEncoder pass)
    {
        if (!gbuffer.TryGetAlphaBlendViews(out var objectAndInstanceId, out var accum, out var reveal, out var depth))
        {
            pass = default;
            return false;
        }

        pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = "WBOIT Accum Pass",
            ColorAttachments =
            [
                new RenderPassColorAttachment
                {
                    View = accum.View, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store,
                    ClearValue = new Color(0, 0, 0, 0)
                },
                new RenderPassColorAttachment
                {
                    View = reveal.View, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store,
                    ClearValue = new Color(1, 0, 0, 0)
                },
                new RenderPassColorAttachment
                {
                    View = objectAndInstanceId.View, LoadOp = LoadOp.Load, StoreOp = StoreOp.Store
                },
            ],
            DepthStencilAttachment = new RenderPassDepthStencilAttachment
            {
                View = depth.View,
                DepthReadOnly = true,
                StencilReadOnly = true,
            },
        });
        return true;
    }

    internal void ConfigureRenderPass(RenderPassEncoder pass, Extent3D sceneViewport)
    {
        pass.SetViewport(0, 0, sceneViewport.Width, sceneViewport.Height, 0, 1);

        pass.SetPipeline(pipeline);
        pass.SetBindGroup(0, sceneBindGroup);
    }

    public void Dispose()
    {
        sceneUniformBuffer.Dispose();
        _loader.Retire(defaultSampler);
        _loader.Retire(sceneBindGroup);
        _loader.Retire(modelBindGroupLayout);
        _loader.Retire(pipeline);
    }

    public bool IsUpToDate(IWboitAccumShader other)
    {
        return shader == other;
    }

    public void DrawMesh(RenderPassEncoder transparentPass, OitInstancedMeshBuffer instances)
    {
        RecreateBindGroup(instances);

        transparentPass.SetVertexBuffer(0, instances.Mesh.VertexBuffer.Buffer,
            instances.Mesh.VertexBuffer.OffsetBytes, instances.Mesh.VertexBuffer.Size);
        transparentPass.SetVertexBuffer(1, instances.InstanceBuffer!.Buffer,
            instances.InstanceBuffer.OffsetBytes, instances.InstanceBuffer.Size);

        transparentPass.SetIndexBuffer(instances.Mesh.IndexBuffer.Buffer, IndexFormat.Uint32,
            instances.Mesh.IndexBuffer.OffsetBytes, instances.Mesh.IndexBuffer.Size);

        transparentPass.SetBindGroup(1, instances.ModelBindGroup!);

        transparentPass.DrawIndexed((u32)(instances.Mesh.IndexBuffer.Size / sizeof(u32)),
            (u32)instances.InstanceInfos.Length, 0, 0, 0);
    }
}
