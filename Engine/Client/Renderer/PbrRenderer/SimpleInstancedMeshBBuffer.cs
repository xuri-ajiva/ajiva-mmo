using System.Runtime.InteropServices;
using Engine.Client.Renderer.Resources;
using WebGpuSharp;

namespace Engine.Client.Renderer.PbrRenderer;

public class SimpleInstancedMeshBBuffer<TAttributes, TInstance>(
    AjivaMesh<TAttributes> mesh,
    AjivaBuffer<TInstance> instanceBuffer,
    params IEnumerable<TInstance> instanceInfos) : IDisposable
    where TAttributes : unmanaged
    where TInstance : unmanaged
{
    public AjivaMesh<TAttributes> Mesh { get; set; } = mesh;
    public AjivaBuffer<TInstance> InstanceBuffer { get; set; } = instanceBuffer;

    internal readonly List<TInstance> _instanceInfos = [..instanceInfos];
    public Span<TInstance> InstanceInfos => CollectionsMarshal.AsSpan(_instanceInfos);

    public void CreateAndWriteBuffers(Queue queue, ResourceManager loader)
    {
        ReadOnlySpan<TInstance> data = InstanceInfos;
        if (data.IsEmpty) return;
        if (InstanceBuffer.Count < (u64)data.Length)
        {
            InstanceBuffer.ResizeWithoutDataPreserve((u64)data.Length);
        }

        InstanceBuffer.QueuedWrite(data, queue);
    }

    public virtual void Dispose()
    {
        Mesh.Dispose();
        InstanceBuffer.Dispose();
    }
}
