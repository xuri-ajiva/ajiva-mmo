using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Assets;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.Renderer;

/// <summary>The GPU-independent parts of turning cooked assets into renderer resources.</summary>
public sealed class CookedAssetTests
{
    [Fact]
    public void Block_compressed_mips_smaller_than_a_block_are_copied_as_one_block()
    {
        var header = new TextureBlobHeader(TextureBlobFormat.Bc7RgbaUnormSrgb, 8, 4, 4);

        Assert.Equal(new Extent3D(8, 4, 1), CookedTexture.CopyExtent(header, 0));
        Assert.Equal(new Extent3D(4, 4, 1), CookedTexture.CopyExtent(header, 1));
        Assert.Equal(new Extent3D(4, 4, 1), CookedTexture.CopyExtent(header, 3));
        Assert.Equal(new Extent3D(1, 1, 1),
            CookedTexture.CopyExtent(new TextureBlobHeader(TextureBlobFormat.Rgba8Unorm, 8, 4, 4), 3));
    }

    [Fact]
    public void Srgb_textures_are_stored_as_srgb_and_shown_in_ui_through_their_unorm_twin()
    {
        Assert.Equal((TextureFormat.BC7RGBAUnormSrgb, TextureFormat.BC7RGBAUnorm),
            CookedTexture.Formats(TextureBlobFormat.Bc7RgbaUnormSrgb));
        Assert.Equal((TextureFormat.RGBA8UnormSrgb, TextureFormat.RGBA8Unorm),
            CookedTexture.Formats(TextureBlobFormat.Rgba8UnormSrgb));
        Assert.Equal((TextureFormat.BC5RGUnorm, TextureFormat.BC5RGUnorm),
            CookedTexture.Formats(TextureBlobFormat.Bc5RgUnorm));
    }

    [Fact]
    public void Materials_set_a_flag_per_bound_texture_and_mark_the_second_uv_set()
    {
        var orm = AssetId.FromKey("orm");
        var material = MaterialData.Default with
        {
            BaseColorFactor = new Vector4(0.5f, 1, 1, 1),
            MetallicRoughnessTexture = orm,
            OcclusionTexture = orm,
            EmissiveTexture = new TextureRef(AssetId.FromKey("glow"), TexCoord: 1),
            EmissiveFactor = new Vector3(1, 0.5f, 0),
            EmissiveStrength = 4,
            AlphaMode = AlphaMode.Mask,
        };

        var uniform = PbrMaterials.ToUniform(material, 3, 7);

        Assert.Equal(PbrMaterials.MetallicRoughnessBit | PbrMaterials.OcclusionBit | PbrMaterials.EmissiveBit
                     | PbrMaterials.EmissiveBit << PbrMaterials.SecondUvShift, uniform.TextureFlags);
        Assert.Equal(new Vector4(0.5f, 1, 1, 1), uniform.BaseColorFactorRef);
        Assert.Equal(new Vector3(4, 2, 0), uniform.EmissiveFactorRef);
        Assert.Equal((1u, 3u, 7u), (uniform.AlphaMode, uniform.MaterialId, uniform.ObjectId));
    }

    [Fact]
    public void The_material_uniform_keeps_the_size_of_its_wgsl_struct()
    {
        // WGSL rounds a struct up to a multiple of 16 bytes; a C# struct that isn't would bind too few bytes.
        Assert.Equal(160, Marshal.SizeOf<PbrMaterial>());
    }

    [Fact]
    public void Only_render_blobs_of_the_gbuffer_layout_are_fetched()
    {
        var hash = BlobHash.Compute([1]);
        var layout = SceneVertex.Layout.Hash;

        Assert.True(AssetResources.IsRenderBlob(new AssetBlob(AssetChannels.Render, layout, hash, 1)));
        Assert.True(AssetResources.IsRenderBlob(new AssetBlob(AssetChannels.Render | AssetChannels.Logic, 0, hash, 1)));
        Assert.False(AssetResources.IsRenderBlob(new AssetBlob(AssetChannels.Render, layout + 1, hash, 1)));
        Assert.False(AssetResources.IsRenderBlob(new AssetBlob(AssetChannels.Render, TextureBlobHeader.MipVariant(0), hash, 1)));
        Assert.False(AssetResources.IsRenderBlob(new AssetBlob(AssetChannels.Collision, 0, hash, 1)));
    }
}
