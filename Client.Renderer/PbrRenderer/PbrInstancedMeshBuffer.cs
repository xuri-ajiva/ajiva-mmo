using System.Numerics;
using Client.Renderer.Resources;
using Client.Wgsl;
using WebGpuSharp;

namespace Client.Renderer.PbrRenderer;

public class PbrInstancedMeshBuffer(
    AjivaMesh<PbrGBufferShader.Attributes> mesh,
    PbrGBufferShader.PbrMaterialUniform materialUniform,
    AjivaBuffer<PbrGBufferShader.PbrMaterialUniform> uniformBuffer,
    AjivaBuffer<PbrGBufferShader.Instance> instanceBuffer,
    params IEnumerable<PbrGBufferShader.Instance> instanceInfos)
    : AdvancedInstancedMeshBuffer<PbrGBufferShader.Attributes, PbrGBufferShader.Instance,
            PbrGBufferShader.PbrMaterialUniform>
        (mesh, materialUniform, uniformBuffer, instanceBuffer, instanceInfos)
{
    // bind groups
    public BindGroup? TextureBindGroup { get; set; }
    public i32 TextureBindGroupHash { get; set; }
    public BindGroup? MaterialBindGroup { get; set; }
    public i32 MaterialBindGroupHash { get; set; }

    /// <summary>Drawn without back-face culling, with back faces lit from their own side.</summary>
    public bool DoubleSided;

    /// <summary><see cref="AdvancedInstancedMeshBuffer{TAttributes,TInstance,TModelUniform}.Mesh"/> is a placeholder until its asset uploads.</summary>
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

    public void Deconstruct(out AjivaBuffer<PbrGBufferShader.Attributes> vertexBuffer, out MeshIndices indexBuffer,
        out AjivaBuffer<PbrGBufferShader.Instance>? instanceBuffer, out BindGroup? textureBindGroup,
        out BindGroup? materialBindGroup, out List<PbrGBufferShader.Instance> instanceInfos)
    {
        vertexBuffer = Mesh.VertexBuffer;
        indexBuffer = Mesh.Indices;
        instanceBuffer = InstanceBuffer;
        textureBindGroup = TextureBindGroup;
        materialBindGroup = MaterialBindGroup;
        instanceInfos = _instanceInfos;
    }

    public override void Dispose()
    {
        base.Dispose();
        if (TextureBindGroup is { } textureBindGroup)
            Mesh.Loader.Retire(textureBindGroup);
        if (MaterialBindGroup is { } materialBindGroup)
            Mesh.Loader.Retire(materialBindGroup);

        BaseColorTexture?.Dispose();
        NormalTexture?.Dispose();
        MetallicRoughnessTexture?.Dispose();
        OcclusionTexture?.Dispose();
        EmissiveTexture?.Dispose();
    }
}