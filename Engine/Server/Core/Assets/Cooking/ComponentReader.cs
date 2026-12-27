using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using Engine.Common.Core.Assets;

namespace Engine.Server.Core.Assets.Cooking;

/// <summary>
/// Reads components from a prefab or level source the way <see cref="PrefabCooker"/> does, without cooking anything, so
/// an editor can preview what a cook would make of them. Keep one per source: its first read is slow.
/// </summary>
/// <param name="resolveAsset">The asset a reference in the source names.</param>
[RequiresUnreferencedCode("Reads components through reflection-based System.Text.Json; editor tooling only.")]
[RequiresDynamicCode("Reads components through reflection-based System.Text.Json; editor tooling only.")]
public sealed class ComponentReader(Func<string, AssetId> resolveAsset)
{
    private readonly JsonSerializerOptions _options = PrefabCooker.CreateComponentOptions([], resolveAsset);

    /// <param name="context">Names the source in errors.</param>
    /// <exception cref="InvalidDataException">The components would not cook.</exception>
    public List<PrefabComponent> Read(IEnumerable<KeyValuePair<string, JsonNode?>> components, string context) =>
        PrefabCooker.ReadComponents(
            components.ToDictionary(component => component.Key, component => JsonSerializer.SerializeToElement(component.Value)),
            context, _options);
}
