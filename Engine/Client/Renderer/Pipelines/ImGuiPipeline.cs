using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.Wgsl;
using WebGpuSharp;

namespace Engine.Client.Renderer.Pipelines;

public class ImGuiPipeline(
    ResourceManager loader,
    IImGuiShader shader,
    RenderPipeline pipeline,
    BindGroupLayout layout0,
    BindGroupLayout layout1,
    BindGroup bind0,
    Sampler pointSampler,
    AjivaBuffer<ImGuiShader.Uniforms> uniformBuffer,
    TextureFormat colorOutputFormat) : IDisposable
{
    public bool IsUpToDate(IImGuiShader currentShader, TextureFormat outputFormat) =>
        shader == currentShader && colorOutputFormat == outputFormat;

    /// <param name="colorOutputFormat">The swapchain's format, <see cref="Engine.Client.WebGpu.GpuSurface.Format"/>.</param>
    public static ImGuiPipeline Create(ResourceManager loader, IImGuiShader shader, TextureFormat colorOutputFormat)
    {
        var device = loader.Gpu.Device;

        var layout0 = shader.CreateBindGroupLayout0(device);
        var layout1 = shader.CreateBindGroupLayout1(device);

        using var pipelineLayout = shader.CreatePipelineLayout(device, layout0, layout1);
        using var shaderModule = shader.CreateShaderModule(device);

        var pipeline = device.CreateRenderPipelineSync(new RenderPipelineDescriptor
        {
            Label = "ImGui Pipeline",
            Layout = pipelineLayout,
            Vertex = new VertexState
            {
                Module = shaderModule,
                EntryPoint = shader.VertexEntryPoint,
                Buffers = shader.GetVertexBufferLayout(VertexStepMode.Vertex),
            },
            Primitive = new PrimitiveState
            {
                Topology = PrimitiveTopology.TriangleList,
                StripIndexFormat = IndexFormat.Undefined,
                FrontFace = FrontFace.CCW,
                CullMode = CullMode.None
            },
            Fragment = new FragmentState
            {
                Module = shaderModule,
                EntryPoint = shader.FragmentEntryPoint,
                Targets =
                [
                    new ColorTargetState
                    {
                        Format = colorOutputFormat,
                        Blend = new BlendState
                        {
                            Color = new BlendComponent
                            {
                                Operation = BlendOperation.Add,
                                SrcFactor = BlendFactor.SrcAlpha,
                                DstFactor = BlendFactor.OneMinusSrcAlpha
                            },
                            Alpha = new BlendComponent
                            {
                                Operation = BlendOperation.Add,
                                SrcFactor = BlendFactor.One,
                                DstFactor = BlendFactor.OneMinusSrcAlpha
                            }
                        },
                        WriteMask = ColorWriteMask.All
                    }
                ],
            }
        });

        var pointSampler = device.CreateSampler(new SamplerDescriptor
        {
            Label = "ImGui PointSampler",
            AddressModeU = AddressMode.Repeat,
            AddressModeV = AddressMode.Repeat,
            AddressModeW = AddressMode.Repeat,
            MagFilter = FilterMode.Nearest,
            MinFilter = FilterMode.Nearest,
            MipmapFilter = MipmapFilterMode.Nearest,
            LodMinClamp = 0,
            LodMaxClamp = 0,
            MaxAnisotropy = 1,
        }) ?? throw new InvalidOperationException("Dawn could not create the ImGui sampler.");

        var uniformBuffer = loader.CreateBuffer<ImGuiShader.Uniforms>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
            label: "ImGui Uniform Buffer");

        var bind0 = shader.CreateBindGroup0(device, layout0, uniformBuffer.Buffer, pointSampler);

        return new ImGuiPipeline(loader, shader, pipeline, layout0, layout1, bind0, pointSampler, uniformBuffer,
            colorOutputFormat);
    }

    public void Dispose()
    {
        loader.Retire(pipeline);
        loader.Retire(bind0);
        loader.Retire(layout0);
        loader.Retire(layout1);
        loader.Retire(pointSampler);
        uniformBuffer.Dispose();
    }

    public BindGroup CreateTextureBindGroup(TextureView textureView) =>
        shader.CreateBindGroup1(loader.Gpu.Device, layout1, textureView, "ImGui Texture BindGroup");

    public RenderPipeline Pipeline => pipeline;
    public TextureFormat OutputFormat => colorOutputFormat;
    public BindGroup BindGroup0 => bind0;

    public void UpdateUniform(ImGuiShader.Uniforms uniforms, Queue queue)
    {
        uniformBuffer.QueuedWrite([uniforms], queue);
    }
}
