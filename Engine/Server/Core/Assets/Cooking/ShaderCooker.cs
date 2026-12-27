using Engine.Common.Core.Assets;
using MemoryPack;

namespace Engine.Server.Core.Assets.Cooking;

/// <summary>
/// Cooks shaders into <see cref="ShaderAssets"/>: one <see cref="AssetType.Shader"/> per class and the
/// <see cref="AssetType.ShaderSet"/> depending on all of them. The set names exactly the shaders given, so cook them
/// all together.
/// </summary>
public static class ShaderCooker
{
    /// <returns>The shader set.</returns>
    public static AssetId Cook(CookSession session, IEnumerable<ShaderData> shaders)
    {
        List<AssetDependency> members = [];
        foreach (var shader in shaders)
        {
            var key = ShaderAssets.Key(shader.Name);
            var blob = session.WriteBlob(AssetChannels.Render, 0, MemoryPackSerializer.Serialize(shader));
            var id = AssetId.FromKey(key);
            session.Add(new AssetEntry(id, AssetType.Shader, key, [blob], []));
            members.Add(new AssetDependency(id, AssetChannels.Render));
        }

        session.Add(new AssetEntry(ShaderAssets.Set, AssetType.ShaderSet, ShaderAssets.SetKey, [], members));
        return ShaderAssets.Set;
    }
}
