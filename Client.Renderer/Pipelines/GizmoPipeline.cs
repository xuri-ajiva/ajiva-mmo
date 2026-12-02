using Client.Renderer.PbrRenderer;
using Client.Renderer.Resources;
using Client.Renderer.VirtualFramebuffers;
using Client.Wgsl;
using WebGpuSharp;

namespace Client.Renderer.Pipelines;

public class GizmoPipeline
{
    private readonly ResourceManager _loader;
    private readonly GBuffer _gBuffer;
    private readonly IGizmoShader _shader;

    private readonly RenderPipeline _pipeline;
    private readonly BindGroupLayout _sceneLayout; // Group 0

    private readonly AjivaBuffer<GizmoShader.SceneUniform> _sceneUniformBuffer;
    private readonly BindGroup _sceneBindGroup; // Group 0

    private GizmoPipeline(
        ResourceManager loader, GBuffer gBuffer, IGizmoShader shader,
        RenderPipeline pipeline, BindGroupLayout sceneLayout,
        AjivaBuffer<GizmoShader.SceneUniform> sceneUniformBuffer,
        BindGroup sceneBindGroup)
    {
        _loader = loader;
        _gBuffer = gBuffer;
        _shader = shader;
        _pipeline = pipeline;
        _sceneLayout = sceneLayout;
        _sceneUniformBuffer = sceneUniformBuffer;
        _sceneBindGroup = sceneBindGroup;
    }

    public static GizmoPipeline Create(ResourceManager loader, IGizmoShader shader, GBuffer gBuffer)
    {
        var device = loader.Gpu.Device;

        var sceneLayout = shader.CreateBindGroupLayout0(device);
        using var pipelineLayout = shader.CreatePipelineLayout(device, sceneLayout);

        var sceneUniformBuffer = loader.CreateBuffer<GizmoShader.SceneUniform>(
            BufferUsage.Uniform | BufferUsage.CopyDst, 1, "Gizmo Scene Uniforms");

        var sceneBindGroup = shader.CreateBindGroup0(device, sceneLayout, sceneUniformBuffer.Buffer,
            ubSceneSize: sceneUniformBuffer.Size);

        using var shaderModule = shader.CreateShaderModule(device);

        var pipeline = device.CreateRenderPipelineSync(new RenderPipelineDescriptor
        {
            Label = "GizmoPipeline",
            Layout = pipelineLayout,
            Vertex = new VertexState
            {
                Module = shaderModule,
                EntryPoint = shader.VertexEntryPoint,
                Buffers = shader.GetVertexBufferLayout(VertexStepMode.Vertex, VertexStepMode.Instance),
            },
            Primitive = new PrimitiveState
            {
                Topology = PrimitiveTopology.TriangleList,
                FrontFace = FrontFace.CCW,
                CullMode = CullMode.None // Gizmos might be visible from inside
            },
            DepthStencil = null, // Always on top, no depth test/write
            Fragment = new FragmentState
            {
                Module = shaderModule,
                EntryPoint = shader.FragmentEntryPoint,
                Targets = shader.ColorTarget(
                    color: new ColorTargetState
                    {
                        Format = gBuffer.OverlayChannelFormat,
                        Blend = new BlendState
                        {
                            Color = new BlendComponent
                            {
                                Operation = BlendOperation.Add, SrcFactor = BlendFactor.OneMinusSrcAlpha,
                                DstFactor = BlendFactor.OneMinusDstAlpha
                            },
                            Alpha = new BlendComponent
                            {
                                Operation = BlendOperation.Add, SrcFactor = BlendFactor.One,
                                DstFactor = BlendFactor.Zero
                            },
                        },
                        WriteMask = ColorWriteMask.All
                    },
                    objectAndInstanceId: new ColorTargetState
                    {
                        Format = gBuffer.ObjectAndInstanceIdFormat, WriteMask = ColorWriteMask.All
                    }
                ),
            }
        });

        return new GizmoPipeline(loader, gBuffer, shader, pipeline, sceneLayout, sceneUniformBuffer, sceneBindGroup);
    }

    public void WriteSceneUniforms(Queue queue, GizmoShader.SceneUniform sceneUniform)
    {
        queue.WriteBuffer(_sceneUniformBuffer.Buffer, _sceneUniformBuffer.OffsetBytes,
            new ReadOnlySpan<GizmoShader.SceneUniform>(ref sceneUniform));
    }

    /// <summary>Begins the overlay pass, or returns false while the G-buffer has no size.</summary>
    internal bool TryBeginGizmoPass(CommandEncoder commands, out RenderPassEncoder pass)
    {
        if (!_gBuffer.TryGetOverlayPass(out var baseColor, out var objectId))
        {
            pass = default;
            return false;
        }

        pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = "Gizmo Pass",
            ColorAttachments =
            [
                new RenderPassColorAttachment { View = baseColor.View, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store },
                new RenderPassColorAttachment { View = objectId.View, LoadOp = LoadOp.Load, StoreOp = StoreOp.Store },
            ],
        });
        return true;
    }

    internal void ConfigureGizmoPass(RenderPassEncoder pass, Extent3D sceneViewport)
    {
        pass.SetViewport(0, 0, sceneViewport.Width, sceneViewport.Height, 0, 1);
        pass.SetPipeline(_pipeline);
        pass.SetBindGroup(0, _sceneBindGroup);
    }

    public void DrawGizmos(RenderPassEncoder pass,
        SimpleInstancedMeshBBuffer<GizmoShader.Attributes, GizmoShader.Instance> instances)
    {
        pass.SetVertexBuffer(0, instances.Mesh.VertexBuffer.Buffer,
            instances.Mesh.VertexBuffer.OffsetBytes, instances.Mesh.VertexBuffer.Size);
        pass.SetVertexBuffer(1, instances.InstanceBuffer!.Buffer,
            instances.InstanceBuffer.OffsetBytes, instances.InstanceBuffer.Size);

        pass.SetIndexBuffer(instances.Mesh.IndexBuffer.Buffer, IndexFormat.Uint32,
            instances.Mesh.IndexBuffer.OffsetBytes, instances.Mesh.IndexBuffer.Size);

        pass.DrawIndexed((u32)(instances.Mesh.IndexBuffer.Size / sizeof(u32)),
            (u32)instances.InstanceInfos.Length, 0, 0, 0);
    }

    public void Dispose()
    {
        _loader.Retire(_pipeline);
        _loader.Retire(_sceneLayout);
        _loader.Retire(_sceneBindGroup);
        _sceneUniformBuffer.Dispose();
    }

    public bool IsUpToDate(IGizmoShader shader)
    {
        return _shader == shader;
    }
}
