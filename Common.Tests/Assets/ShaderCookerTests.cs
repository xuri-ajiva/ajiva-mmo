using Common.Assets;
using MemoryPack;
using Server.Common.Assets.Cooking;
using Xunit;

namespace Common.Tests.Assets;

public sealed class ShaderCookerTests
{
    [Fact]
    public void Each_shader_becomes_an_asset_and_the_set_depends_on_all_of_them()
    {
        var session = new CookSession(new MemoryBlobStore());
        ShaderData gizmo = new("GizmoShader", 0x1234, "@vertex fn vs_main() {}"), imgui = new("ImGuiShader", 0x5678, "");

        var set = ShaderCooker.Cook(session, [gizmo, imgui]);

        Assert.Equal(ShaderAssets.Set, set);
        var catalog = session.BuildCatalog(null);
        var closure = catalog.ResolveClosure(set, AssetChannels.Render);
        Assert.Equal(AssetType.ShaderSet, closure.Assets.Single(entry => entry.Id == set).Type);
        var shaders = closure.Assets.Where(entry => entry.Type == AssetType.Shader).ToList();
        Assert.Equal(new HashSet<AssetId> { AssetId.FromKey("shaders/GizmoShader"), AssetId.FromKey("shaders/ImGuiShader") },
            shaders.Select(entry => entry.Id).ToHashSet());
        foreach (var entry in shaders)
        {
            using var stream = session.Store.OpenRead(Assert.Single(entry.Blobs).Hash)!;
            var bytes = new u8[stream.Length];
            stream.ReadExactly(bytes);
            Assert.Contains(MemoryPackSerializer.Deserialize<ShaderData>(bytes), new[] { gizmo, imgui });
        }
    }
}
