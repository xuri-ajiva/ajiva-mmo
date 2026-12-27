using System.Text.Json.Nodes;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Assets.Generation;
using Hexa.NET.ImGui;
using Engine.Server.Core.Assets.Cooking;

namespace Engine.Editor.Documents;

/// <summary>Edits which generator makes a part of a level, and an input for each field the generator declares.</summary>
internal static class GeneratorInspector
{
    private const string ParametersKey = "parameters";

    /// <param name="level">The node's <c>sublevel</c>.</param>
    public static bool Draw(JsonObject level, AssetFields assets)
    {
        var name = level["generator"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
        var changed = false;
        if (ImGui.BeginCombo("Generator", name))
        {
            foreach (var known in LevelGenerators.All.OrderBy(known => known.Name, StringComparer.Ordinal))
            {
                if (!ImGui.Selectable(known.Name, known.Name == name) || known.Name == name) continue;
                level["generator"] = name = known.Name;
                level.Remove(ParametersKey);
                changed = true;
            }

            ImGui.EndCombo();
        }

        changed |= JsonFields.Choice(level, "generate", "Runs", GenerateWhen.Cook, when => when.ToLowerInvariant());
        ImGui.SetItemTooltip("Cook: once, when the level is cooked.\nLoad: on every server and client that comes near.");
        changed |= JsonFields.Integer(level, "seed", "Seed", 0, 0, i32.MaxValue);
        ImGui.SetItemTooltip("What runs on load and has no seed is different in each cluster.\nRight click to take the seed out.");
        ImGui.SameLine();
        if (ImGui.SmallButton("Another"))
        {
            level["seed"] = Random.Shared.Next(1, 1_000_000);
            changed = true;
        }

        if (LevelGenerators.Find(name) is not { } generator) return changed;
        var parameters = level[ParametersKey] as JsonObject ?? [];
        ImGui.PushID(ParametersKey);
        foreach (var field in generator.Fields) changed |= Draw(field, parameters, Attach, assets);
        ImGui.PopID();
        if (changed) Attach();
        return changed;

        // Only once something is set, so that looking at a node doesn't change its file.
        void Attach()
        {
            if (parameters.Parent is null && parameters.Count > 0) level[ParametersKey] = parameters;
        }
    }

    private static bool Draw(GeneratorField field, JsonObject parameters, Action attach, AssetFields assets)
    {
        var changed = field switch
        {
            NumberField { IsWhole: true } number =>
                JsonFields.Integer(parameters, field.Name, field.Name, (i32)number.Initial, (i32)number.Min, (i32)number.Max),
            NumberField number => JsonFields.Drag(parameters, field.Name, field.Name, number.Initial,
                Math.Clamp(number.Initial / 100, 0.005f, 100), number.Min, number.Max),
            FlagField flag => JsonFields.Checkbox(parameters, field.Name, field.Name, flag.Initial),
            _ => false,
        };
        if (field is SlotField slot) return DrawSlot(slot, parameters, attach, assets);
        ImGui.SetItemTooltip(field.Description);
        return changed;
    }

    private static bool DrawSlot(SlotField slot, JsonObject parameters, Action attach, AssetFields assets)
    {
        List<string> references = parameters[slot.Name] switch
        {
            JsonArray many => [.. many.Select(Text)],
            { } one => [Text(one)],
            null => [],
        };
        ImGui.Text(slot.Name);
        ImGui.SetItemTooltip(slot.Description);
        ImGui.PushID(slot.Name);
        ImGui.Indent();
        var changed = false;
        // One more than there are, to drop the next one on.
        var count = slot.IsMany ? references.Count + 1 : 1;
        for (var i = 0; i < count; i++)
        {
            var (index, reference) = (i, i < references.Count ? references[i] : "");
            var required = i == 0 && !slot.IsOptional ? "It can't work without one." : null;
            ImGui.PushID(i);
            var (type, alternative) = slot.Kind switch
            {
                GeneratorSlotKind.Material => (AssetType.Material, AssetType.None),
                GeneratorSlotKind.Entities => (AssetType.Prefab, AssetType.None),
                _ => (AssetType.Mesh, AssetType.Prefab),
            };
            // An emptied field of many is taken out.
            if (AssetField.Draw(slot.IsMany ? $"{i + 1}" : "##slot", ref reference, type, required, assets, picked => Set(index, picked), alternative: alternative))
            {
                Set(index, reference);
                changed = true;
            }

            ImGui.PopID();
        }

        ImGui.Unindent();
        ImGui.PopID();
        return changed;

        void Set(i32 index, string reference)
        {
            if (index < references.Count) references[index] = reference;
            else references.Add(reference);
            references.RemoveAll(string.IsNullOrWhiteSpace);
            if (references.Count == 0) parameters.Remove(slot.Name);
            else if (slot.IsMany) parameters[slot.Name] = new JsonArray([.. references.Select(text => (JsonNode)text)]);
            else parameters[slot.Name] = references[0];
            attach();
        }

        static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
    }
}
