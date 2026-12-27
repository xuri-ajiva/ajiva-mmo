using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Wgsl;

namespace Engine.Client.Renderer.Instancing
{
    public class RenderableInstanceCollection : IDisposable
    {
        /// <summary>Opaque and transparent ones; the material says which.</summary>
        public List<PbrInstancedMeshBuffer> Meshes { get; set; } = [];

        public List<SimpleInstancedMeshBBuffer<GizmoVertex, TransformInstance>>
            GizmoMeshes { get; set; } = [];

        public void Dispose()
        {
            foreach (var mesh in Meshes) mesh.Dispose();
            Meshes.Clear();
            foreach (var mesh in GizmoMeshes) mesh.Dispose();
            GizmoMeshes.Clear();
        }
    }
}