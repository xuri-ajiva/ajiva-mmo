using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Client.Renderer;
using Client.Renderer.Resources;
using Client.Renderer.VirtualFramebuffers;
using Client.Wgsl;
using GlmSharp;
using Microsoft.Extensions.Logging;
using RmlUiNet;
using StbImageSharp;
using Client.WebGpu;
using WebGpuSharp;

namespace Client.UI.Desktop.wgpu;

public unsafe class RmlWebGpuRenderer(
    ILoggerFactory loggerFactory,
    ResourceManager loader,
    IShaderManager shaderManager,
    u32 width = 1920,
    u32 height = 1080)
    : RenderInterface
{
    // The bind group is only valid with the layout it was created for, which changes when the shader reloads.
    private class TextureAndBindGroup(AjivaTexture texture)
    {
        public AjivaTexture Texture { get; } = texture;
        public BindGroup? BindGroup { get; set; }
        public BindGroupLayout? BindGroupLayout { get; set; }
    }

    private readonly GeometryMemoryPool<Vertex> _memoryPool = new(loader, loggerFactory.CreateLogger<GeometryMemoryPool<Vertex>>());
    private readonly SimpleObjectToHandle<GeometryRent<Vertex>> _geometryBuffers = new();
    private readonly SimpleObjectToHandle<TextureAndBindGroup> _textureBindings = new();
    private readonly ILogger<RmlWebGpuRenderer> _logger = loggerFactory.CreateLogger<RmlWebGpuRenderer>();

    private IRmlShader? _currentShader;
    private BindGroupLayout? _sceneBindGroupLayout, _textureBindGroupLayout;
    private RenderPipeline? _pipeline;
    private Sampler? _sampler;
    private AjivaBuffer<RmlShader.SceneUniform>? _uniformBuffer;
    private AjivaBuffer<RmlShader.TranslationUniform>? _translationBuffer;
    private BindGroup? _backupTextBind;
    public RenderTexture? OutputFramebuffer;

    private BindGroup? _sceneBind;

    // Each draw binds one TranslationUniform through a dynamic offset, which must be a multiple of the device's
    // minUniformBufferOffsetAlignment (256 on most adapters). Draw i's uniform therefore sits at element
    // i * _translationSlotElements, and the elements in between are padding.
    private u32 _translationSlotElements;

    public void Initialize()
    {
        _memoryPool.Initialize();
        _translationSlotElements = TranslationSlotElements(loader.Gpu.Device.GetLimits().MinUniformBufferOffsetAlignment);
    }

    private static u32 TranslationSlotElements(u32 offsetAlignment)
    {
        var elementSize = (u32)Unsafe.SizeOf<RmlShader.TranslationUniform>();
        var slotBytes = (elementSize + offsetAlignment - 1) / offsetAlignment * offsetAlignment;
        if (slotBytes % elementSize != 0)
            throw new InvalidOperationException(
                $"The uniform offset alignment {offsetAlignment} is not a multiple of TranslationUniform's {elementSize} bytes.");
        return slotBytes / elementSize;
    }

    [MemberNotNullWhen(true, nameof(_pipeline), nameof(_currentShader), nameof(_uniformBuffer), nameof(_translationBuffer),
        nameof(OutputFramebuffer), nameof(_sceneBindGroupLayout), nameof(_textureBindGroupLayout), nameof(_sampler),
        nameof(_backupTextBind))]
    private bool PipelineReady =>
        _pipeline is not null && _currentShader is not null && _uniformBuffer is not null &&
        _translationBuffer is not null && OutputFramebuffer is not null && _sceneBindGroupLayout is not null &&
        _textureBindGroupLayout is not null && _sampler is not null && _backupTextBind is not null;

    [MemberNotNull(nameof(_pipeline), nameof(_currentShader), nameof(_uniformBuffer), nameof(_translationBuffer),
        nameof(OutputFramebuffer), nameof(_sceneBindGroupLayout), nameof(_textureBindGroupLayout), nameof(_sampler),
        nameof(_backupTextBind))]
    private void RecreatePipelineIfNeeded(IRmlShader shader)
    {
        if (_currentShader == shader && PipelineReady) return;
        RetirePipelineObjects();
        _currentShader = shader;
        var device = loader.Gpu.Device;
        _uniformBuffer ??= loader.CreateBuffer<RmlShader.SceneUniform>(BufferUsage.CopyDst | BufferUsage.Uniform, 1,
            "Rml_Scene_Uniform_Buffer");
        _translationBuffer ??= loader.CreateBuffer<RmlShader.TranslationUniform>(
            BufferUsage.CopyDst | BufferUsage.Uniform, 1,
            "Rml_Translation_Uniform_Buffer");
        OutputFramebuffer ??=
            RenderTexture.Create(loader, TextureFormat.RGBA8Unorm, width, height, "Rml_Output_Framebuffer");

        _sceneBindGroupLayout = shader.CreateBindGroupLayout0(device, ubTranslationHasDynamicOffset: true);
        _textureBindGroupLayout = shader.CreateBindGroupLayout1(device);

        _backupTextBind = shader.CreateBindGroup1(device, _textureBindGroupLayout, loader.DefaultTexture.View);

        using var pipelineLayout = shader.CreatePipelineLayout(device, _sceneBindGroupLayout, _textureBindGroupLayout);
        using var module = shader.CreateShaderModule(device);

        _pipeline = device.CreateRenderPipelineSync(new RenderPipelineDescriptor
        {
            Label = "Rml_Render_Pipeline",
            Layout = pipelineLayout,
            Vertex = new VertexState
            {
                Module = module,
                EntryPoint = shader.VertexEntryPoint,
                Buffers = shader.GetVertexBufferLayout(VertexStepMode.Vertex),
            },
            Primitive = new PrimitiveState
            {
                CullMode = CullMode.None,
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
                        Format = OutputFramebuffer.ColorFormat,
                        Blend = new BlendState
                        {
                            // One 1 - Src Alpha Add
                            Color = new BlendComponent
                            {
                                Operation = BlendOperation.Add, SrcFactor = BlendFactor.One,
                                DstFactor = BlendFactor.OneMinusSrcAlpha
                            },
                            // One 1 - Src Alpha Subtract RGBA
                            Alpha = new BlendComponent
                            {
                                Operation = BlendOperation.Add, SrcFactor = BlendFactor.One,
                                DstFactor = BlendFactor.OneMinusSrcAlpha
                            },
                        },
                        WriteMask = ColorWriteMask.All
                    }
                ]
            },
        });
        _sampler = device.CreateSampler(new SamplerDescriptor
        {
            AddressModeU = AddressMode.Repeat,
            AddressModeV = AddressMode.Repeat,
            AddressModeW = AddressMode.Repeat,
            MagFilter = FilterMode.Linear,
            MinFilter = FilterMode.Linear,
            MipmapFilter = MipmapFilterMode.Nearest,
            LodMinClamp = 0,
            LodMaxClamp = 0,
        }) ?? throw new InvalidOperationException("Dawn could not create the RmlUi sampler.");
    }

    private void RetirePipelineObjects()
    {
        RetireIfSet(ref _sceneBind);
        RetireIfSet(ref _backupTextBind);
        RetireIfSet(ref _pipeline);
        RetireIfSet(ref _sampler);
        RetireIfSet(ref _sceneBindGroupLayout);
        RetireIfSet(ref _textureBindGroupLayout);
    }

    private void RetireIfSet<T>(ref T? resource) where T : class, IDisposable
    {
        if (resource is not null) loader.Retire(resource);
        resource = null;
    }

    public void StartCapture()
    {
        _pendingRenders.Clear();
        _translationUniforms.Clear();
    }

    private record struct GeometryRender(IntPtr Geometry, IntPtr Texture, i32 Translation);

    private readonly List<GeometryRender> _pendingRenders = [];
    private readonly List<RmlShader.TranslationUniform> _translationUniforms = [];

    public void ExecuteRender()
    {
        var shader = shaderManager.GetCurrentShader<IRmlShader>();
        RecreatePipelineIfNeeded(shader);

        RetireIfSet(ref _sceneBind);

        OutputFramebuffer.TryGetTargets(out var outputView);

        // write scene uniform
        var uniforms = new RmlShader.SceneUniform
        {
            //Transform = mat4.Identity,
            Size = new vec2(width, height)
        };

        // write translation uniforms
        if (_translationBuffer.Count < (u64)_translationUniforms.Count)
            _translationBuffer.ResizeWithoutDataPreserve((u64)_translationUniforms.Count);

        var gpu = loader.Gpu;
        _sceneBind = _currentShader.CreateBindGroup0(gpu.Device, _sceneBindGroupLayout,
            _uniformBuffer.Buffer, _sampler, _translationBuffer.Buffer);

        using var commands = gpu.Device.CreateCommandEncoder(new CommandEncoderDescriptor
        {
            Label = "Rml_UI_Command_Encoder"
        });
        using (var pass = commands.BeginRenderPass(new RenderPassDescriptor
               {
                   Label = "Rml_UI_Pass",
                   ColorAttachments =
                   [
                       new RenderPassColorAttachment
                       {
                           View = outputView.View, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store
                       }
                   ],
               }))
        {
            pass.SetPipeline(_pipeline);
            pass.SetViewport(0, 0, width, height, 0, 1);

            foreach (var pendingRender in _pendingRenders)
            {
                ResolveGeometryRender(pass, pendingRender);
            }
        }

        var queue = gpu.Queue;
        _uniformBuffer.QueuedWrite(new ReadOnlySpan<RmlShader.SceneUniform>(ref uniforms), queue);
        _translationBuffer.QueuedWrite(CollectionsMarshal.AsSpan(_translationUniforms), queue);
        commands.FinishAndSubmit(queue);
    }

    private void ResolveGeometryRender(RenderPassEncoder pass, GeometryRender request)
    {
        var (geometry, texture, translation) = request;
        var handle = geometry.ToInt32();
        if (!_geometryBuffers.TryGet(handle, out var geomBuffers))
        {
            _logger.LogWarning("Invalid geometry handle {Handle}", handle);
            return;
        }

        BindGroup? textureBindGroup = null;
        if (_textureBindings.TryGet(texture.ToInt32(), out var texHandle) && texHandle is not null)
        {
            if (texHandle.BindGroupLayout != _textureBindGroupLayout)
            {
                if (texHandle.BindGroup is not null) loader.Retire(texHandle.BindGroup);
                texHandle.BindGroup = _currentShader!.CreateBindGroup1(loader.Gpu.Device, _textureBindGroupLayout!,
                    texHandle.Texture.View);
                texHandle.BindGroupLayout = _textureBindGroupLayout;
            }

            textureBindGroup = texHandle.BindGroup;
        }

        pass.SetBindGroup(0, _sceneBind!, (u32)translation * (u32)Unsafe.SizeOf<RmlShader.TranslationUniform>());

        pass.SetBindGroup(1, textureBindGroup ?? _backupTextBind!);

        pass.SetVertexBuffer(0, geomBuffers.VertexBuffer.Buffer, geomBuffers.VertexBuffer.OffsetBytes,
            geomBuffers.VertexBuffer.Size);
        pass.SetIndexBuffer(geomBuffers.IndexBuffer.Buffer, IndexFormat.Uint32, geomBuffers.IndexBuffer.OffsetBytes,
            geomBuffers.IndexBuffer.Size);
        pass.DrawIndexed(geomBuffers.IndexCount, 1, geomBuffers.FirstIndex,
            (i32)geomBuffers.BaseVertex, 0);

        _logger.LogTrace("Rendered geometry with handle {Handle} using texture {TextureHandle}", handle, texHandle);
    }


    public override IntPtr CompileGeometry(Vertex* vertices, i32 vertexCount, i32* indices, i32 indexCount)
    {
        var geometryRent = _memoryPool.Rent(new ReadOnlySpan<Vertex>(vertices, vertexCount),
            new ReadOnlySpan<u32>(indices, indexCount), loader.Gpu.Queue);
        var handle = _geometryBuffers.Register(geometryRent);
        _logger.LogTrace("Compiled geometry with handle {Handle}: {VertexCount} vertices, {IndexCount} indices", handle,
            vertexCount, indexCount);
        return handle;
    }

    public override void RenderGeometry(IntPtr geometry, Vector2f translation, IntPtr texture)
    {
        var element = _translationUniforms.Count;
        _translationUniforms.Add(new RmlShader.TranslationUniform
        {
            Translation = new vec2(translation.X, translation.Y),
            HasTexture = texture.ToInt32()
        });
        for (var i = 1; i < _translationSlotElements; i++)
            _translationUniforms.Add(default);
        _pendingRenders.Add(new GeometryRender(geometry, texture, element));
    }

    public override void ReleaseGeometry(IntPtr geometry)
    {
        var handle = geometry.ToInt32();
        if (_geometryBuffers.TryGet(handle, out var geomBuffers))
        {
            _memoryPool.Return(geomBuffers);
            _geometryBuffers.Unregister(handle);
            _logger.LogTrace("Released geometry with handle {Handle}", handle);
        }
        else
        {
            _logger.LogWarning("Attempted to release invalid geometry handle {Handle}", handle);
        }
    }

    public override IntPtr LoadTexture(ref Vector2i textureDimensions, string source)
    {
        var texture = TryLoadTexture(source, out var img)
            ? AjivaTexture.FromData(img)
            : loader.DefaultTexture.Reference();

        textureDimensions = new Vector2i((i32)texture.Size.Width, (i32)texture.Size.Height);
        return _textureBindings.Register(new TextureAndBindGroup(texture));
    }

    private bool TryLoadTexture(string path, out TextureData texture)
    {
        try
        {
            using var stream = new FileStream(loader.FindFile(path), FileMode.Open, FileAccess.Read, FileShare.Read);
            var image = ImageResult.FromStream(stream, ColorComponents.RedGreenBlueAlpha);
            var extent = new Extent3D((u32)image.Width, (u32)image.Height, 1);

            texture = loader.CreateTexture(TextureUsage.TextureBinding | TextureUsage.CopyDst,
                Path.GetFileNameWithoutExtension(path), 1, extent, TextureFormat.RGBA8Unorm, TextureAspect.All);
            texture.WriteTexture(MemoryMarshal.Cast<u8, Rgba32>(image.Data), extent, mipLevel: 0);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to synchronously load texture {Path}", path);
            texture = default!;
            return false;
        }
    }

    public override IntPtr GenerateTexture(u8* source, i32 numBytes, Vector2i dimensions)
    {
        var pixelData = new ReadOnlySpan<u8>(source, numBytes);
        var img = AjivaTexture.FromData(loader.CreateTexture(TextureUsage.CopyDst | TextureUsage.TextureBinding,
            "UI_Generated_Texture", 1, new Extent3D((u32)dimensions.X, (u32)dimensions.Y, 1),
            TextureFormat.RGBA8Unorm, TextureAspect.All));
        img.WriteTexture(MemoryMarshal.Cast<u8, u32>(pixelData), new Extent3D((u32)dimensions.X, (u32)dimensions.Y, 1));

        return _textureBindings.Register(new TextureAndBindGroup(img));
    }

    public override void ReleaseTexture(IntPtr textureHandle)
    {
        var handle = textureHandle.ToInt32();
        if (_textureBindings.TryGet(handle, out var texBinding))
        {
            if (texBinding.BindGroup is not null) loader.Retire(texBinding.BindGroup);
            texBinding.Texture.Dispose();
            _textureBindings.Unregister(handle);
            _logger.LogTrace("Released texture with handle {Handle}", handle);
        }
        else
        {
            _logger.LogWarning("Attempted to release invalid texture handle {Handle}", handle);
        }
    }

    public override void EnableScissorRegion(bool enable)
    {
        base.EnableScissorRegion(enable);
    }

    public override void SetScissorRegion(i32 x, i32 y, i32 width, i32 height)
    {
        base.SetScissorRegion(x, y, width, height);
    }

    public override void SetTransform(IntPtr transform)
    {
        base.SetTransform(transform);
    }

    public override void Test()
    {
        base.Test();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        _memoryPool.Dispose();
        RetirePipelineObjects();
        _uniformBuffer?.Dispose();
        _translationBuffer?.Dispose();
        OutputFramebuffer?.Release();
    }

    public string DebugInfo()
    {
        var (vertexBufferCount, indexBufferCount, avgVertexFragmentation, avgIndexFragmentation, allocatedBytes,
            totalUsedBytes) = _memoryPool.GetStats();
        return $"""
                Current Shader: {_currentShader?.GetType().Name ?? "None"}
                Drawn Geometries: {_pendingRenders.Count}
                Geometry Buffers: {_geometryBuffers.Count}
                Texture Bindings: {_textureBindings.Count}
                Output Framebuffer: {(OutputFramebuffer != null ? $"{OutputFramebuffer.Width}x{OutputFramebuffer.Height}" : "None")}
                Pool Allocated: {allocatedBytes / 1024} KB
                Pool Used: {totalUsedBytes / 1024} KB
                Vertex Buffers: {vertexBufferCount}, Avg Fragmentation: {avgVertexFragmentation:P2}
                Index Buffers: {indexBufferCount}, Avg Fragmentation: {avgIndexFragmentation:P2}
                """;
    }
}