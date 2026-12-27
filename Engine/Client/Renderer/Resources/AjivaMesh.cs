using WebGpuSharp;

namespace Engine.Client.Renderer.Resources;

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

/// <summary>A mesh's own 32-bit index buffer.</summary>
public sealed class MeshIndices(AjivaBuffer<u32> indices) : IDisposable
{
    public u32 Count => (u32)indices.Count;
    public u64 Size => indices.Size;

    public void Bind(RenderPassEncoder pass) =>
        pass.SetIndexBuffer(indices.Buffer, IndexFormat.Uint32, indices.OffsetBytes, indices.Size);

    public void Dispose() => indices.Dispose();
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
