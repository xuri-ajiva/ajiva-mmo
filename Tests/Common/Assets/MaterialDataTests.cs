using System.Numerics;
using Engine.Common.Core.Assets;
using MemoryPack;
using Engine.Server.Core.Assets.Cooking;
using Xunit;

namespace Tests.Common.Assets;

public sealed class MaterialDataTests
{
    [Fact]
    public void The_default_material_has_the_gltf_defaults()
    {
        var material = MaterialData.Default;

        Assert.Equal(Vector4.One, material.BaseColorFactor);
        Assert.Equal((1f, 1f, 1f, 1f, 1f), (material.MetallicFactor, material.RoughnessFactor, material.NormalScale,
            material.OcclusionStrength, material.EmissiveStrength));
        Assert.Equal(Vector3.Zero, material.EmissiveFactor);
        Assert.Equal((AlphaMode.Opaque, 0.5f, false), (material.AlphaMode, material.AlphaCutoff, material.DoubleSided));
        Assert.Empty(material.Textures);
    }

    [Fact]
    public void A_shared_orm_texture_is_listed_once_and_everything_survives_memorypack()
    {
        var orm = AssetId.FromKey("orm");
        var material = MaterialData.Default with
        {
            BaseColorTexture = AssetId.FromKey("albedo"),
            MetallicRoughnessTexture = orm,
            OcclusionTexture = new TextureRef(orm, TexCoord: 1),
            AlphaMode = AlphaMode.Blend,
        };

        var copy = MemoryPackSerializer.Deserialize<MaterialData>(MemoryPackSerializer.Serialize(material));

        Assert.Equal([AssetId.FromKey("albedo"), orm], material.Textures);
        Assert.Equal(material, copy);
        Assert.Equal(1, copy!.OcclusionTexture.TexCoord);
    }

    [Fact]
    public void An_hdrp_mask_map_becomes_orm_with_the_remaps_applied()
    {
        var material = new UnityMaterial("m", Vector4.One, null, null, 1, "mask", Metallic: 1, Smoothness: 1,
            MetallicRemap: new Vector2(0, 1), SmoothnessRemap: new Vector2(0.2f, 1), AORemap: new Vector2(0.5f, 1),
            null, Vector3.Zero, Transparent: false, AlphaCutoffEnabled: false, 0.5f, false);
        u8[] texel = [255, 0, 77, 255]; // metallic 1, occlusion 0, detail mask (ignored), smoothness 1

        HdrpMaskMap.ToOrm(texel, material);

        Assert.Equal([128, 0, 255, 255], texel); // occlusion remapped to 0.5, roughness 0, metallic 1
    }
}
