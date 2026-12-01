using System.Collections.Generic;
using System.Linq;

namespace WgslGenerator;

/// <summary>
/// The GPU library the generated binding helpers are written against, chosen per project with the MSBuild property
/// <c>WgslGeneratorApi</c> (<c>WebGpuSharp</c> by default, or <c>Silk</c>). Everything that differs between the
/// libraries lives here; the shader translation itself does not depend on it.
/// </summary>
internal abstract class GpuApi
{
    public const string PropertyName = "WgslGeneratorApi";

    /// <summary>Null for an unknown name, which the generator reports.</summary>
    public static GpuApi? For(string? name) => name switch
    {
        null or "" or "WebGpuSharp" => new WebGpuSharpApi(),
        "Silk" => new SilkApi(),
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

    protected static string MinSize(BindingEntryInfo entry) =>
        $"{entry.Name}MinSize ?? (ulong)Marshal.SizeOf<{entry.TypeName}>()";

    protected static string Size(BindingEntryInfo entry) =>
        $"{entry.Name}Size ?? (ulong)Marshal.SizeOf<{entry.TypeName}>()";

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

    public override string ViewDimension(string wgslTypeName) => $"{TextureViewDimension}." + (
        wgslTypeName.Contains("3d") ? "D3"
        : wgslTypeName.Contains("1d") ? "D1"
        : wgslTypeName.Contains("2d_array") ? "D2Array"
        : wgslTypeName.Contains("cube_array") ? "CubeArray"
        : wgslTypeName.Contains("cube") ? "Cube"
        : "D2");

    public override string LayoutEntry(BindingEntryInfo entry)
    {
        var head = $"new {Ns}BindGroupLayoutEntry {{ Binding = {entry.Binding}, Visibility = {Visibility(entry)}, ";
        return entry.BindingType switch
        {
            BindingType.Uniform or BindingType.Storage or BindingType.ReadOnlyStorage =>
                head + $"Buffer = new {Ns}BufferBindingLayout {{ Type = {Ns}BufferBindingType.{entry.BindingType}, " +
                $"HasDynamicOffset = {entry.Name}HasDynamicOffset, MinBindingSize = {MinSize(entry)} }} }}",
            BindingType.Filtering or BindingType.NonFiltering or BindingType.Comparison =>
                head + $"Sampler = new {Ns}SamplerBindingLayout {{ Type = {Ns}SamplerBindingType.{entry.BindingType} }} }}",
            _ =>
                head + $"Texture = new {Ns}TextureBindingLayout {{ SampleType = {Ns}TextureSampleType.{entry.TextureFormat}, " +
                $"ViewDimension = {entry.Name}ViewDimension, Multisampled = {entry.Name}Multisampled }} }}",
        };
    }

    /// <summary>
    /// WebGPU rejects writable storage buffers visible to the vertex stage, so those stay fragment and compute only.
    /// Everything else is visible to every stage, which keeps one layout usable by any pipeline of the shader.
    /// </summary>
    private static string Visibility(BindingEntryInfo entry) => entry.BindingType == BindingType.Storage
        ? $"{Ns}ShaderStage.Fragment | {Ns}ShaderStage.Compute"
        : $"{Ns}ShaderStage.Vertex | {Ns}ShaderStage.Fragment | {Ns}ShaderStage.Compute";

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

// PROTOTYPE: output for Silk.NET.WebGPU.Safe, kept until Client.Renderer is ported to WebGPUSharp
// (docs/webgpu-plan.md, step 5), then deleted together with WgslGeneratorApi=Silk.
internal sealed class SilkApi : GpuApi
{
    private const string Safe = "global::Silk.NET.WebGPU.Safe.";

    public override string[] Usings => ["Silk.NET.WebGPU", "Silk.NET.WebGPU.Safe"];

    public override string Device => Safe + "DevicePtr";
    public override string BindGroupLayout => Safe + "BindGroupLayoutPtr";
    public override string BindGroup => Safe + "BindGroupPtr";
    public override string PipelineLayout => Safe + "PipelineLayoutPtr";
    public override string Buffer => "BufferPtr";
    public override string Sampler => "SamplerPtr";
    public override string TextureView => "TextureViewPtr";
    public override string ShaderModule => "ShaderModulePtr";
    public override string VertexBufferLayout => Safe + "VertexBufferLayout";
    public override string VertexStepMode => "VertexStepMode";
    public override string TextureViewDimension => "TextureViewDimension";

    public override string ViewDimension(string wgslTypeName) => "TextureViewDimension." + (
        wgslTypeName.Contains("3d") ? "Dimension3D"
        : wgslTypeName.Contains("1d") ? "Dimension1D"
        : wgslTypeName.Contains("2d_array") ? "Dimension2DArray"
        : wgslTypeName.Contains("cube_array") ? "DimensionCubeArray"
        : wgslTypeName.Contains("cube") ? "DimensionCube"
        : "Dimension2D");

    public override string LayoutEntry(BindingEntryInfo entry)
    {
        const string stages = "ShaderStage.Vertex | ShaderStage.Fragment | ShaderStage.Compute";
        return entry.BindingType switch
        {
            BindingType.Uniform or BindingType.Storage or BindingType.ReadOnlyStorage =>
                $"{Safe}BindGroupLayoutEntries.Buffer({entry.Binding}, {stages}, BufferBindingType.{entry.BindingType}, " +
                $"{MinSize(entry)}, {entry.Name}HasDynamicOffset)",
            BindingType.Filtering or BindingType.NonFiltering or BindingType.Comparison =>
                $"{Safe}BindGroupLayoutEntries.Sampler({entry.Binding}, {stages}, SamplerBindingType.{entry.BindingType})",
            _ =>
                $"{Safe}BindGroupLayoutEntries.Texture({entry.Binding}, {stages}, TextureSampleType.{entry.TextureFormat}, " +
                $"{entry.Name}ViewDimension, {entry.Name}Multisampled)",
        };
    }

    public override string CreateBindGroupLayout(IReadOnlyList<string> entries) =>
        $"device.CreateBindGroupLayout([{Join(entries)}], label: label)";

    public override string BindGroupEntry(BindingEntryInfo entry) => entry.BindingType switch
    {
        BindingType.Uniform or BindingType.Storage or BindingType.ReadOnlyStorage =>
            $"{Safe}BindGroupEntries.Buffer({entry.Binding}, {entry.Name}Buffer, {entry.Name}Offset, {Size(entry)})",
        BindingType.Filtering or BindingType.NonFiltering or BindingType.Comparison =>
            $"{Safe}BindGroupEntries.Sampler({entry.Binding}, {entry.Name})",
        _ => $"{Safe}BindGroupEntries.Texture({entry.Binding}, {entry.Name}View)",
    };

    public override string CreateBindGroup(IReadOnlyList<string> entries) =>
        $"device.CreateBindGroup(layout, [{Join(entries)}], label: label)";

    public override string VertexAttribute(string formatName, string offset, uint location) =>
        $"new global::Silk.NET.WebGPU.VertexAttribute(VertexFormat.{formatName}, offset: (uint){offset}, shaderLocation: {location})";

    public override string VertexBufferLayoutValue(string stride, string stepMode, IReadOnlyList<string> attributes) =>
        $"new {VertexBufferLayout}((uint){stride}, {stepMode}, [{Join(attributes)}])";

    public override string CreatePipelineLayout(IReadOnlyList<string> bindGroupLayouts) =>
        $"device.CreatePipelineLayout([{Join(bindGroupLayouts)}], label: label)";

    public override IReadOnlyList<(string Type, string Name)> ShaderModuleParameters =>
        [(PipelineLayout, "pipelineLayout"), ("string", "label")];

    public override string CreateShaderModule(string shaderSource, ShaderEntryInfo entryPoints)
    {
        var hints = new[] { entryPoints.Fragment, entryPoints.Vertex, entryPoints.Compute }
            .Where(entry => entry?.EntryPoint is not null)
            .Select(entry => $"new {Safe}ShaderModuleCompilationHint(\"{entry!.EntryPoint}\", pipelineLayout)");
        return $"device.CreateShaderModuleWGSL({shaderSource}, [{string.Join(", ", hints)}], label: label)";
    }
}
