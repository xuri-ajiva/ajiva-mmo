using System.Collections.Generic;

namespace WgslGenerator;

/// <summary>
/// The GPU library the generated binding helpers are written against, chosen per project with the MSBuild property
/// <c>WgslGeneratorApi</c>. <c>WebGpuSharp</c> (the default) is the only one so far. Everything library-specific lives
/// here; the shader translation itself does not depend on it.
/// </summary>
internal abstract class GpuApi
{
    public const string PropertyName = "WgslGeneratorApi";

    /// <summary>Null for an unknown name, which the generator reports.</summary>
    public static GpuApi? For(string? name) => name switch
    {
        null or "" or "WebGpuSharp" => new WebGpuSharpApi(),
        _ => null,
    };

    public abstract string[] Usings { get; }

    public abstract string Device { get; }
    public abstract string BindGroupLayout { get; }
    public abstract string BindGroup { get; }
    public abstract string PipelineLayout { get; }
    public abstract string Buffer { get; }
    public abstract string Sampler { get; }
    public abstract string TextureView { get; }
    public abstract string ShaderModule { get; }
    public abstract string VertexBufferLayout { get; }
    public abstract string VertexStepMode { get; }
    public abstract string TextureViewDimension { get; }
    public abstract string ShaderStage { get; }

    /// <summary>The binding size that means everything from the offset to the end of the buffer.</summary>
    public abstract string WholeSize { get; }

    /// <summary>A view dimension from the WGSL texture type name, as an expression.</summary>
    public abstract string ViewDimension(string wgslTypeName);

    /// <summary>A bind group layout entry. Parameter names follow the generated method's conventions.</summary>
    public abstract string LayoutEntry(BindingEntryInfo entry);

    /// <summary>The body expression of CreateBindGroupLayoutN, using <c>device</c> and <c>label</c>.</summary>
    public abstract string CreateBindGroupLayout(IReadOnlyList<string> entries);

    public abstract string BindGroupEntry(BindingEntryInfo entry);

    /// <summary>The body expression of CreateBindGroupN, using <c>device</c>, <c>layout</c> and <c>label</c>.</summary>
    public abstract string CreateBindGroup(IReadOnlyList<string> entries);

    public abstract string VertexAttribute(string formatName, string offset, uint location);

    public abstract string VertexBufferLayoutValue(string stride, string stepMode, IReadOnlyList<string> attributes);

    /// <summary>The body expression of CreatePipelineLayout, using <c>device</c> and <c>label</c>.</summary>
    public abstract string CreatePipelineLayout(IReadOnlyList<string> bindGroupLayouts);

    /// <summary>Parameters of CreateShaderModule after <c>device</c>; the last is always <c>label</c>.</summary>
    public abstract IReadOnlyList<(string Type, string Name)> ShaderModuleParameters { get; }

    /// <summary>The body expression of CreateShaderModule, using <c>device</c>, <c>label</c> and the source constant.</summary>
    public abstract string CreateShaderModule(string shaderSource, ShaderEntryInfo entryPoints);

    /// <summary>The smallest buffer the layout accepts; 0 (checked per draw) for a runtime-sized array.</summary>
    protected static string MinSize(BindingEntryInfo entry) =>
        $"{entry.Name}MinSize ?? " + (entry.IsRuntimeSized ? "0" : $"(ulong)Marshal.SizeOf<{entry.TypeName}>()");

    /// <summary>The bytes to bind; the rest of the buffer for a runtime-sized array.</summary>
    protected string Size(BindingEntryInfo entry) =>
        $"{entry.Name}Size ?? " + (entry.IsRuntimeSized ? WholeSize : $"(ulong)Marshal.SizeOf<{entry.TypeName}>()");

    protected static string Join(IEnumerable<string> items) => string.Join(",\r\n", items);
}

internal sealed class WebGpuSharpApi : GpuApi
{
    private const string Ns = "global::WebGpuSharp.";

    // System.Buffer and WebGpuSharp.Buffer would collide under using directives, so every name is qualified.
    public override string[] Usings => [];

    public override string Device => Ns + "Device";
    public override string BindGroupLayout => Ns + "BindGroupLayout";
    public override string BindGroup => Ns + "BindGroup";
    public override string PipelineLayout => Ns + "PipelineLayout";
    public override string Buffer => Ns + "Buffer";
    public override string Sampler => Ns + "Sampler";
    public override string TextureView => Ns + "TextureView";
    public override string ShaderModule => Ns + "ShaderModule";
    public override string VertexBufferLayout => Ns + "VertexBufferLayout";
    public override string VertexStepMode => Ns + "VertexStepMode";
    public override string TextureViewDimension => Ns + "TextureViewDimension";
    public override string ShaderStage => Ns + "ShaderStage";
    public override string WholeSize => Ns + "FFI.WebGPU_FFI.WHOLE_SIZE";

    public override string ViewDimension(string wgslTypeName) => $"{TextureViewDimension}." + (
        wgslTypeName.Contains("3d") ? "D3"
        : wgslTypeName.Contains("1d") ? "D1"
        : wgslTypeName.Contains("2d_array") ? "D2Array"
        : wgslTypeName.Contains("cube_array") ? "CubeArray"
        : wgslTypeName.Contains("cube") ? "Cube"
        : "D2");

    public override string LayoutEntry(BindingEntryInfo entry)
    {
        var head = $"new {Ns}BindGroupLayoutEntry {{ Binding = {entry.Binding}, Visibility = {Visibility(entry)} | extraVisibility, ";
        return entry.BindingType switch
        {
            BindingType.Uniform or BindingType.Storage or BindingType.ReadOnlyStorage =>
                head + $"Buffer = new {Ns}BufferBindingLayout {{ Type = {Ns}BufferBindingType.{entry.BindingType}, " +
                $"HasDynamicOffset = {entry.Name}HasDynamicOffset, MinBindingSize = {MinSize(entry)} }} }}",
            BindingType.Filtering or BindingType.NonFiltering or BindingType.Comparison =>
                head + $"Sampler = new {Ns}SamplerBindingLayout {{ Type = {Ns}SamplerBindingType.{entry.BindingType} }} }}",
            BindingType.StorageTexture =>
                head + $"StorageTexture = new {Ns}StorageTextureBindingLayout {{ Access = {Ns}StorageTextureAccess.WriteOnly, " +
                $"Format = {Ns}TextureFormat.{entry.TextureFormat}, ViewDimension = {ViewDimension(entry.TypeName)} }} }}",
            _ =>
                head + $"Texture = new {Ns}TextureBindingLayout {{ SampleType = {Ns}TextureSampleType.{entry.TextureFormat}, " +
                $"ViewDimension = {entry.Name}ViewDimension, Multisampled = {entry.Name}Multisampled }} }}",
        };
    }

    /// <summary>
    /// Per-stage visibility derived from which shader entry points (and local helpers they call) read or write the
    /// binding. Writable storage is never exposed to the vertex stage.
    /// </summary>
    private static string Visibility(BindingEntryInfo entry)
    {
        var stage = entry.Visibility;
        if (entry.BindingType is BindingType.Storage or BindingType.StorageTexture)
            stage &= ~WgslGenerator.ShaderStage.Vertex;

        var parts = new List<string>(3);
        if ((stage & WgslGenerator.ShaderStage.Vertex) != 0) parts.Add($"{Ns}ShaderStage.Vertex");
        if ((stage & WgslGenerator.ShaderStage.Fragment) != 0) parts.Add($"{Ns}ShaderStage.Fragment");
        if ((stage & WgslGenerator.ShaderStage.Compute) != 0) parts.Add($"{Ns}ShaderStage.Compute");
        if (parts.Count > 0) return string.Join(" | ", parts);

        return entry.BindingType is BindingType.Storage or BindingType.StorageTexture
            ? $"{Ns}ShaderStage.Fragment | {Ns}ShaderStage.Compute"
            : $"{Ns}ShaderStage.Vertex | {Ns}ShaderStage.Fragment | {Ns}ShaderStage.Compute";
    }

    public override string CreateBindGroupLayout(IReadOnlyList<string> entries) =>
        $"device.CreateBindGroupLayout(new {Ns}BindGroupLayoutDescriptor {{ Label = label, Entries = [{Join(entries)}] }})";

    public override string BindGroupEntry(BindingEntryInfo entry) => entry.BindingType switch
    {
        BindingType.Uniform or BindingType.Storage or BindingType.ReadOnlyStorage =>
            $"new {Ns}BindGroupEntry {{ Binding = {entry.Binding}, Buffer = {entry.Name}Buffer, " +
            $"Offset = {entry.Name}Offset, Size = {Size(entry)} }}",
        BindingType.Filtering or BindingType.NonFiltering or BindingType.Comparison =>
            $"new {Ns}BindGroupEntry {{ Binding = {entry.Binding}, Sampler = {entry.Name} }}",
        _ => $"new {Ns}BindGroupEntry {{ Binding = {entry.Binding}, TextureView = {entry.Name}View }}",
    };

    public override string CreateBindGroup(IReadOnlyList<string> entries) =>
        $"device.CreateBindGroup(new {Ns}BindGroupDescriptor {{ Label = label, Layout = layout, Entries = [{Join(entries)}] }})";

    public override string VertexAttribute(string formatName, string offset, uint location) =>
        $"new {Ns}VertexAttribute {{ Format = {Ns}VertexFormat.{formatName}, Offset = (ulong){offset}, ShaderLocation = {location} }}";

    public override string VertexBufferLayoutValue(string stride, string stepMode, IReadOnlyList<string> attributes) =>
        $"new {VertexBufferLayout} {{ ArrayStride = (ulong){stride}, StepMode = {stepMode}, Attributes = [{Join(attributes)}] }}";

    public override string CreatePipelineLayout(IReadOnlyList<string> bindGroupLayouts) =>
        $"device.CreatePipelineLayout(new {Ns}PipelineLayoutDescriptor {{ Label = label, BindGroupLayouts = [{Join(bindGroupLayouts)}] }})";

    public override IReadOnlyList<(string Type, string Name)> ShaderModuleParameters => [("string", "label")];

    public override string CreateShaderModule(string shaderSource, ShaderEntryInfo entryPoints) =>
        $"device.CreateShaderModuleWGSL(label, new {Ns}ShaderModuleWGSLDescriptor {{ Code = {shaderSource} }})";
}
