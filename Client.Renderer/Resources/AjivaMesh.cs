using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Client.Renderer.Resources;

public class MeshData<TAttributes>(
    ResourceManager loader,
    string label,
    AjivaBuffer<TAttributes> vertexBuffer,
    MeshIndices indices)
    : GpuResource<MeshData<TAttributes>>(loader, label) where TAttributes : unmanaged
{
    public AjivaBuffer<TAttributes> VertexBuffer { get; set; } = vertexBuffer;
    public MeshIndices Indices { get; set; } = indices;

    protected override void Destroy()
    {
        VertexBuffer.Dispose();
        Indices.Dispose();
    }

    public MeshData<TAttributes> Clone(string? label)
    {
        return new MeshData<TAttributes>(Loader, $"CopyOf::{Label}::as::{label}",
            VertexBuffer, Indices) { _clone = true };
    }
}

/// <summary>A mesh's index buffer: 16-bit indices when every vertex fits, 32-bit otherwise.</summary>
public sealed class MeshIndices : IDisposable
{
    private readonly AjivaBuffer<u16>? _narrow;
    private readonly AjivaBuffer<u32>? _wide;

    public MeshIndices(AjivaBuffer<u16> indices)
    {
        _narrow = indices;
        Format = IndexFormat.Uint16;
    }

    public MeshIndices(AjivaBuffer<u32> indices)
    {
        _wide = indices;
        Format = IndexFormat.Uint32;
    }

    public IndexFormat Format { get; }
    public u32 Count => (u32)(_narrow?.Count ?? _wide!.Count);
    public Buffer Buffer => _narrow?.Buffer ?? _wide!.Buffer;
    public u64 OffsetBytes => _narrow?.OffsetBytes ?? _wide!.OffsetBytes;
    public u64 Size => _narrow?.Size ?? _wide!.Size;

    public void Bind(RenderPassEncoder pass) => pass.SetIndexBuffer(Buffer, Format, OffsetBytes, Size);

    public void Dispose()
    {
        _narrow?.Dispose();
        _wide?.Dispose();
    }
}

public class AjivaMesh<TAttributes>(MeshData<TAttributes> data)
    : GpuResourceHandle<MeshData<TAttributes>>(data) where TAttributes : unmanaged
{
    public bool IsDisposed => Data.IsDisposed;
    public AjivaBuffer<TAttributes> VertexBuffer => Data.VertexBuffer;
    public MeshIndices Indices => Data.Indices;

    /// <summary>Another handle to the same mesh; the caller disposes it.</summary>
    public AjivaMesh<TAttributes> Reference() => new(Data);

    public AjivaMesh<TAttributes> Clone(string? label = null)
    {
        var clone = Data.Clone(label);
        return new AjivaMesh<TAttributes>(clone);
    }
}
