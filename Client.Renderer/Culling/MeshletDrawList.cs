using System.Runtime.InteropServices;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Resources;
using Client.Wgsl;
using GlmSharp;

namespace Client.Renderer.Culling;

/// <summary>
/// What an indirect draw can't change halfway: the pipeline and the textures. All meshlets of a view that share these
/// are drawn by one draw.
/// </summary>
/// <param name="Textures">Null where the pass needs none.</param>
internal readonly record struct MeshletBucket(bool Masked, bool DoubleSided, MaterialTextureSet? Textures);

/// <summary>
/// The instances one view may draw, as the work list of <see cref="InstanceCullShader"/>, sorted into buckets. Buckets
/// are drawn in the order their first draw was added, so add opaque draws before masked and near ones before far.
/// </summary>
/// <remarks>Reused frame after frame; filling it allocates only when the scene grows.</remarks>
internal sealed class MeshletDrawList
{
    /// <summary>Marks a batch's bucket as double-sided; its meshlets are drawn even when they show only their back.</summary>
    private const u32 DoubleSidedBit = 1u << 31;

    private const u32 InstancesPerBatch = 64; // One workgroup of InstanceCullShader.
    public const u32 MeshletsPerChunk = 64; // One workgroup of MeshletCullShader.

    private readonly List<InstanceCullShader.Batch> _batches = [];
    private readonly List<MeshletBucket> _buckets = [];
    private readonly Dictionary<MeshletBucket, u32> _bucketIndices = [];

    public ReadOnlySpan<InstanceCullShader.Batch> Batches => CollectionsMarshal.AsSpan(_batches);
    public ReadOnlySpan<MeshletBucket> Buckets => CollectionsMarshal.AsSpan(_buckets);

    /// <summary>How many chunks, meshlets and triangles there are if nothing is culled.</summary>
    public (u64 Chunks, u64 Meshlets, u64 Triangles) Most { get; private set; }

    public void Clear()
    {
        _batches.Clear();
        _buckets.Clear();
        _bucketIndices.Clear();
        Most = default;
    }

    /// <param name="draw">Its instances must be written.</param>
    /// <param name="opaqueTextures">Whether opaque and transparent materials need their textures in this view; masked ones always do.</param>
    public void Add(PbrInstancedMeshBuffer draw, bool opaqueTextures)
    {
        var instances = (u32)draw.InstanceInfos.Length;
        if (instances == 0) return;

        var masked = draw.Material.AlphaMode == 1u /* Mask */;
        var bucket = new MeshletBucket(masked, draw.DoubleSided, masked || opaqueTextures ? draw.Textures : null);
        ref var index = ref CollectionsMarshal.GetValueRefOrAddDefault(_bucketIndices, bucket, out var known);
        if (!known)
        {
            index = (u32)_buckets.Count;
            _buckets.Add(bucket);
        }

        var geometry = draw.Mesh.Geometry;
        for (var first = 0u; first < instances; first += InstancesPerBatch)
        {
            _batches.Add(new InstanceCullShader.Batch
            {
                Center = new vec3(geometry.Center.X, geometry.Center.Y, geometry.Center.Z),
                Radius = geometry.Radius,
                FirstInstance = draw.FirstInstance + first,
                InstanceCount = Math.Min(InstancesPerBatch, instances - first),
                FirstMeshlet = geometry.Meshlets.First,
                MeshletCount = geometry.Meshlets.Count,
                Bucket = draw.DoubleSided ? index | DoubleSidedBit : index,
            });
        }

        var most = Most;
        Most = (most.Chunks + (u64)instances * ((geometry.Meshlets.Count + MeshletsPerChunk - 1) / MeshletsPerChunk),
            most.Meshlets + (u64)instances * geometry.Meshlets.Count,
            most.Triangles + (u64)instances * geometry.TriangleCount);
    }
}
