using Engine.Client.Renderer.Culling;
using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.Wgsl;
using WebGpuSharp;

namespace Engine.Client.Renderer.Pipelines;

/// <summary>Draws opaque and masked casters into a shadow map with <see cref="ShadowDepthShader"/>.</summary>
/// <remarks>
/// Opaque materials need neither a fragment shader (which keeps early depth testing) nor textures; masked ones run the
/// alpha test.
/// </remarks>
internal sealed class ShadowCasterPipelines : IDisposable
{
    private readonly ResourceManager _loader;
    private readonly RenderPipeline _opaque, _opaqueDoubleSided, _masked, _maskedDoubleSided;

    /// <param name="casterLayout">Group 0 of the shader.</param>
    /// <param name="nearer">Which depths win: those smaller than what is there, or larger with reversed depth.</param>
    /// <param name="front">How front faces wind in this view.</param>
    public ShadowCasterPipelines(ResourceManager loader, IShadowDepthShader shader, PbrPipeline materials,
        BindGroupLayout casterLayout, string label, CompareFunction nearer, FrontFace front)
    {
        _loader = loader;
        var device = loader.Gpu.Device;
        using var maskedLayout =
            shader.CreatePipelineLayout(device, casterLayout, materials.SceneDataLayout, materials.TextureLayout);
        using var opaqueLayout = device.CreatePipelineLayout(new PipelineLayoutDescriptor
        {
            Label = $"{label}_Opaque_Layout",
            BindGroupLayouts = [casterLayout, materials.SceneDataLayout],
        });
        using var module = shader.CreateShaderModule(device);
        _opaque = Create(label, opaqueLayout, CullMode.Back, alphaTest: false);
        _opaqueDoubleSided = Create($"{label}_DoubleSided", opaqueLayout, CullMode.None, alphaTest: false);
        _masked = Create($"{label}_Masked", maskedLayout, CullMode.Back, alphaTest: true);
        _maskedDoubleSided = Create($"{label}_Masked_DoubleSided", maskedLayout, CullMode.None, alphaTest: true);
        For = bucket => (bucket.Masked, bucket.DoubleSided) switch
        {
            (false, false) => _opaque,
            (false, true) => _opaqueDoubleSided,
            (true, false) => _masked,
            (true, true) => _maskedDoubleSided,
        };

        RenderPipeline Create(string name, PipelineLayout layout, CullMode cullMode, bool alphaTest) =>
            device.CreateRenderPipelineSync(new RenderPipelineDescriptor
            {
                Label = name,
                Layout = layout,
                Vertex = new VertexState { Module = module, EntryPoint = shader.VertexEntryPoint },
                Primitive = new PrimitiveState
                {
                    Topology = PrimitiveTopology.TriangleList,
                    FrontFace = front,
                    CullMode = cullMode,
                },
                DepthStencil = new DepthStencilState
                {
                    Format = SunShadowPipeline.DepthFormat,
                    DepthCompare = nearer,
                    DepthWriteEnabled = OptionalBool.True,
                    StencilFront = new StencilFaceState { Compare = CompareFunction.Always },
                    StencilBack = new StencilFaceState { Compare = CompareFunction.Always },
                },
                Multisample = new MultisampleState { Count = 1, Mask = u32.MaxValue },
                Fragment = alphaTest
                    ? new FragmentState { Module = module, EntryPoint = shader.FragmentEntryPoint, Targets = [] }
                    : null,
            });
    }

    public Func<MeshletBucket, RenderPipeline> For { get; }

    public void Dispose()
    {
        foreach (var pipeline in (ReadOnlySpan<RenderPipeline>)[_opaque, _opaqueDoubleSided, _masked, _maskedDoubleSided])
            _loader.Retire(pipeline);
    }
}
