using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Assets;

namespace Engine.Client.Renderer.PbrRenderer;

/// <summary>
/// One instanced draw: a mesh, a material and instances, as ranges of <see cref="SceneBuffers"/>. The values are
/// kept here and reach the GPU with <see cref="Write"/>, which also makes the ranges, so a draw can be put together on
/// any thread. <see cref="Write"/> belongs to the render thread.
/// </summary>
public sealed class PbrInstancedMeshBuffer(
    PbrMesh mesh,
    PbrMaterial material,
    params IEnumerable<SceneInstance> instanceInfos) : IDisposable
{
    private readonly ResourceManager _loader = mesh.Loader;
    private PbrMaterial _material = material;
    private u32 _instanceCapacity;
    private u64 _writtenVersion;

    public PbrMesh Mesh { get; set; } = mesh;
    public ref PbrMaterial Material => ref _material;

    public readonly List<SceneInstance> _instanceInfos = [..instanceInfos];
    public Span<SceneInstance> InstanceInfos => CollectionsMarshal.AsSpan(_instanceInfos);

    /// <summary>
    /// Goes up when the instances change, so that whoever follows them only looks again then. 0 if whoever changes them
    /// doesn't count: then they can be different any time.
    /// </summary>
    public u64 InstancesVersion { get; private set; }

    /// <summary>Has to be called from now on, whenever something changes the instances.</summary>
    public void CountInstancesChange() => InstancesVersion++;

    /// <summary>For tools, which don't know whether the draw's owner counts changes.</summary>
    public void InstancesEdited()
    {
        if (InstancesVersion != 0) InstancesVersion++;
    }

    /// <summary>The first of its instances in <see cref="SceneBuffers.Instances"/>.</summary>
    public u32 FirstInstance { get; private set; }

    /// <summary>Its material in <see cref="SceneBuffers.Materials"/>; null until the first <see cref="Write"/>.</summary>
    public u32? MaterialIndex { get; private set; }

    /// <summary>The textures as the pipelines bind them, kept current by <c>PbrPipeline.UpdateTextures</c>.</summary>
    internal MaterialTextureSet? Textures { get; set; }

    /// <summary>Drawn over the opaque meshes, letting them through. It tints sunlight instead of casting a shadow.</summary>
    public bool Transparent => _material.AlphaMode == (u32)AlphaMode.Blend;

    /// <summary>Whether it is drawn into shadow maps.</summary>
    public bool CastsShadows { get; init; } = true;

    /// <summary>
    /// Drawn without back-face culling, with back faces lit from their own side. For thin sheets: a closed transparent
    /// mesh would count twice, once for each wall that light or the view passes.
    /// </summary>
    public bool DoubleSided;

    /// <summary><see cref="Mesh"/> is a placeholder until its asset uploads.</summary>
    public bool MeshPending;

    /// <summary>
    /// A world-space box around every instance, for culling whole draws; null when unknown, and the draw is never
    /// culled. Whoever moves the instances must update or clear it.
    /// </summary>
    public (Vector3 Min, Vector3 Max)? WorldBounds;

    // values
    public AjivaTexture? BaseColorTexture;
    public AjivaTexture? NormalTexture;
    public AjivaTexture? MetallicRoughnessTexture;
    public AjivaTexture? OcclusionTexture;
    public AjivaTexture? EmissiveTexture;

    /// <summary>Writes the material, and every instance unless they are as they were.</summary>
    public void Write()
    {
        WriteMaterial();
        var instances = InstanceInfos;
        if (instances.IsEmpty || (InstancesVersion != 0 && InstancesVersion == _writtenVersion)) return;
        _writtenVersion = InstancesVersion;

        var buffer = _loader.SceneBuffers.Instances;
        if (_instanceCapacity < instances.Length)
        {
            var capacity = Math.Max((u32)instances.Length, _instanceCapacity * 2);
            FreeInstances();
            (FirstInstance, _instanceCapacity) = (buffer.Allocate(capacity), capacity);
        }

        for (var i = 0; i < instances.Length; i++)
        {
            instances[i].MaterialIndex = MaterialIndex!.Value;
            instances[i].IndexInDraw = (u32)i;
        }

        buffer.Write(FirstInstance, instances);
    }

    /// <summary>Writes <see cref="Material"/> again after it changed.</summary>
    public void WriteMaterial()
    {
        var buffer = _loader.SceneBuffers.Materials;
        MaterialIndex ??= buffer.Allocate(1);
        buffer.Write(MaterialIndex.Value, new ReadOnlySpan<PbrMaterial>(ref _material));
    }

    /// <summary>Frees the current range after the frame, whose earlier commands may read it.</summary>
    private void FreeInstances()
    {
        if (_instanceCapacity == 0) return;
        var (buffer, first, capacity) = (_loader.SceneBuffers.Instances, FirstInstance, _instanceCapacity);
        _loader.AfterFrame(() => buffer.Free(first, capacity));
        _instanceCapacity = 0;
    }

    public void Dispose()
    {
        Mesh.Dispose();
        FreeInstances();
        if (MaterialIndex is { } index)
        {
            var buffer = _loader.SceneBuffers.Materials;
            _loader.AfterFrame(() => buffer.Free(index, 1));
            MaterialIndex = null;
        }

        Textures?.Release();
        Textures = null;
        BaseColorTexture?.Dispose();
        NormalTexture?.Dispose();
        MetallicRoughnessTexture?.Dispose();
        OcclusionTexture?.Dispose();
        EmissiveTexture?.Dispose();
    }
}
