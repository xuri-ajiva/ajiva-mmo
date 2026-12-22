using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Reflection;
using System.Text.Json.Nodes;
using Client.Editor.Assets;
using Common.Assets;
using Common.Ecs;
using Hexa.NET.ImGui;

namespace Client.Editor.Documents;

/// <summary>
/// Generic reflection-based ImGui inspector for any registered serializable <see cref="ComponentType"/> stored as a
/// <see cref="JsonObject"/> on an editable document node.
/// </summary>
[RequiresUnreferencedCode("Reflects over registered ECS component structs for editor UI.")]
public static class ComponentInspector
{
    /// <summary>
    /// Draws editable fields for all <paramref name="components"/> by name, plus an Add Component dropdown.
    /// Returns true if any component was added, removed, or modified.
    /// </summary>
    /// <param name="openMaterial">Shows the material that the components name; without it there is no button for that.</param>
    public static bool Draw(Dictionary<string, JsonObject> components, string? documentFilePath = null, Action? onAsyncChange = null,
        Action? openMaterial = null)
    {
        var changed = false;
        string? toRemove = null;

        foreach (var (compName, compObj) in components.ToArray())
        {
            // Transform components are edited via the unified Transform section above.
            if (compName.Equals("Position", StringComparison.OrdinalIgnoreCase) ||
                compName.Equals("Rotation", StringComparison.OrdinalIgnoreCase) ||
                compName.Equals("Scale", StringComparison.OrdinalIgnoreCase))
                continue;

            var open = JsonFields.RemovableHeader(compName, $"comp_{compName}", out var remove);
            if (remove) toRemove = compName;

            if (!open) continue;

            ComponentType? type = null;
            try { type = ComponentTypes.Find(compName); }
            catch (AmbiguousMatchException) { }

            if (type is null)
            {
                ImGui.TextDisabled("(Unregistered component type)");
                continue;
            }

            ImGui.PushID(compName);
            changed |= DrawFields(type.ClrType, compObj, documentFilePath, onAsyncChange, openMaterial);
            ImGui.PopID();
        }

        if (toRemove is not null)
        {
            components.Remove(toRemove);
            changed = true;
        }

        ImGui.Separator();
        if (ImGui.BeginCombo("##add_component", "+ Add Component"))
        {
            foreach (var type in ComponentTypes.All.OrderBy(t => t.ClrType.Name))
            {
                if (!type.Serializable) continue;
                var shortName = type.ClrType.Name;
                if (components.ContainsKey(shortName)) continue;
                if (shortName is "Position" or "Rotation" or "Scale") continue;

                if (ImGui.Selectable(shortName))
                {
                    components[shortName] = CreateDefaultJson(type.ClrType);
                    changed = true;
                }
            }

            ImGui.EndCombo();
        }

        return changed;
    }

    /// <summary>Draws the fields of one component; see <see cref="Draw"/>.</summary>
    internal static bool DrawFields([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] Type clrType, JsonObject obj, string? documentFilePath, Action? onAsyncChange, Action? openMaterial)
    {
        var changed = false;
        foreach (var field in clrType.GetFields(BindingFlags.Public | BindingFlags.Instance))
            changed |= DrawMember(field.Name, field.FieldType, obj, documentFilePath, onAsyncChange, openMaterial);
        foreach (var prop in clrType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop.CanRead && prop.CanWrite && prop.GetIndexParameters().Length == 0)
                changed |= DrawMember(prop.Name, prop.PropertyType, obj, documentFilePath, onAsyncChange, openMaterial);
        }

        return changed;
    }

    private static bool DrawMember(string name, Type type, JsonObject obj, string? documentFilePath, Action? onAsyncChange,
        Action? openMaterial)
    {
        if (type == typeof(f32))
        {
            var val = obj[name]?.GetValue<f32>() ?? 0f;
            if (ImGui.DragFloat(name, ref val, 0.05f))
            {
                obj[name] = val;
                return true;
            }
        }
        else if (type == typeof(i32) || type == typeof(u32) || type == typeof(u16) || type == typeof(u8))
        {
            var val = obj[name]?.GetValue<i32>() ?? 0;
            if (ImGui.DragInt(name, ref val))
            {
                obj[name] = val;
                return true;
            }
        }
        else if (type == typeof(bool))
        {
            var val = obj[name]?.GetValue<bool>() ?? false;
            if (ImGui.Checkbox(name, ref val))
            {
                obj[name] = val;
                return true;
            }
        }
        else if (type == typeof(Vector3))
        {
            var val = PrefabDocument.ReadVec3(obj[name], Vector3.Zero);
            if (ImGui.DragFloat3(name, ref val, 0.05f))
            {
                obj[name] = PrefabDocument.WriteVec3(val);
                return true;
            }
        }
        else if (type == typeof(Quaternion))
        {
            var q = PrefabDocument.ReadQuat(obj[name], Quaternion.Identity);
            var euler = ToEulerDegrees(q);
            if (ImGui.DragFloat3(name, ref euler, 0.5f))
            {
                obj[name] = PrefabDocument.WriteQuat(FromEulerDegrees(euler));
                return true;
            }
        }
        else if (type.IsEnum)
        {
            var names = Enum.GetNames(type);
            var current = obj[name]?.GetValue<string>() ?? names.FirstOrDefault() ?? "";
            var idx = Math.Max(0, Array.FindIndex(names, n => n.Equals(current, StringComparison.OrdinalIgnoreCase)));
            if (ImGui.Combo(name, ref idx, names, names.Length))
            {
                obj[name] = names[idx];
                return true;
            }
        }
        else if (type == typeof(AssetId))
        {
            var expected = EditorDragDrop.InferTypeFromFieldName(name);
            var val = obj[name]?.GetValue<string>() ?? "";
            ImGui.SetNextItemWidth(MathF.Max(100, ImGui.GetContentRegionAvail().X - 150));
            var edited = ImGui.InputText(name, ref val, 256);
            if (EditorDragDrop.TryAccept(expected, out var dropped))
            {
                if (expected is AssetType.Mesh or AssetType.Material && ModelPartPicker.IsRawModelReference(dropped))
                {
                    var defaultDir = Path.Combine(Client.Editor.Workspace.EditorPaths.FindResourcesRoot(), "Props");
                    Action<string>? autoMat = null;
                    if (expected == AssetType.Mesh && obj.ContainsKey("Material") &&
                        string.IsNullOrWhiteSpace(obj["Material"]?.GetValue<string>()))
                        autoMat = matRef => obj["Material"] = matRef;

                    EditorDragDrop.PendingModelPick = new(dropped, expected, documentFilePath, defaultDir, picked =>
                    {
                        obj[name] = picked;
                        onAsyncChange?.Invoke();
                    }, autoMat);
                }
                else
                {
                    val = dropped;
                    edited = true;
                }
            }

            ImGui.SameLine();
            if (ImGui.SmallButton($"...##browse_{name}"))
                EditorDragDrop.PendingCatalogFilter = expected;
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"Browse {expected} assets in Catalog");
            if (expected == AssetType.Material && openMaterial is not null)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton($"Open##{name}")) openMaterial();
                ImGui.SetItemTooltip("Look at it and change it in the Material panel");
            }

            if (edited)
            {
                obj[name] = val;
                return true;
            }
        }
        else
        {
            ImGui.TextDisabled($"{name}: ({type.Name})");
        }

        return false;
    }

    /// <summary>Whether <see cref="DrawFields"/> has a widget for everything in the component.</summary>
    internal static bool CanEdit([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] Type clrType) =>
        Members(clrType).All(member => member.Type == typeof(f32) || member.Type == typeof(i32) || member.Type == typeof(u32) ||
                                       member.Type == typeof(u16) || member.Type == typeof(u8) || member.Type == typeof(bool) ||
                                       member.Type == typeof(Vector3) || member.Type == typeof(Quaternion) ||
                                       member.Type == typeof(AssetId) || member.Type.IsEnum);

    /// <summary>A component as <see cref="DrawFields"/> edits it. Members it has no widget for are left out.</summary>
    /// <param name="nameOf">What to call an asset, instead of by its id.</param>
    internal static JsonObject ToJson(object component, Func<AssetId, string?> nameOf)
    {
        var obj = new JsonObject();
        foreach (var (name, _, read) in Members(component.GetType()))
        {
            JsonNode? value = read(component) switch
            {
                f32 number => number,
                i32 number => number,
                u32 number => (i32)Math.Min(number, i32.MaxValue),
                u16 number => (i32)number,
                u8 number => (i32)number,
                bool flag => flag,
                Vector3 vector => PrefabDocument.WriteVec3(vector),
                Quaternion rotation => PrefabDocument.WriteQuat(rotation),
                AssetId id => id == default ? "" : nameOf(id) ?? id.ToString(),
                Enum choice => choice.ToString(),
                _ => null,
            };
            if (value is not null) obj[name] = value;
        }

        return obj;
    }

    /// <summary>The members a component is made of, as <see cref="DrawFields"/> shows them.</summary>
    internal static IEnumerable<(string Name, Type Type, Func<object, object?> Read)> Members([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] Type clrType) =>
    [
        .. clrType.GetFields(BindingFlags.Public | BindingFlags.Instance)
            .Select(field => (field.Name, field.FieldType, (Func<object, object?>)field.GetValue)),
        .. clrType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.CanRead && property.CanWrite && property.GetIndexParameters().Length == 0)
            .Select(property => (property.Name, property.PropertyType, (Func<object, object?>)property.GetValue)),
    ];

    public static JsonObject CreateDefaultJson([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] Type clrType)
    {
        if (clrType == typeof(RigidBody))
        {
            return new JsonObject
            {
                ["Type"] = "Dynamic",
                ["Shape"] = "Box",
                ["Size"] = PrefabDocument.WriteVec3(new Vector3(0.5f)),
                ["Material"] = "Wood",
            };
        }

        if (clrType == typeof(Scale)) return new JsonObject { ["Value"] = PrefabDocument.WriteVec3(Vector3.One) };
        if (clrType == typeof(Emitter))
        {
            return new JsonObject
            {
                ["Effect"] = nameof(ParticleEffectKind.Fire),
                ["Mode"] = nameof(EmitterMode.Continuous),
                ["Delay"] = 0f,
                ["Scale"] = 1f,
                ["Offset"] = PrefabDocument.WriteVec3(Vector3.Zero),
            };
        }

        if (clrType == typeof(PointLight))
        {
            return new JsonObject
            {
                ["Color"] = PrefabDocument.WriteVec3(Vector3.One),
                ["Intensity"] = 10f,
                ["Radius"] = 8f,
                ["Offset"] = PrefabDocument.WriteVec3(Vector3.Zero),
                ["CastShadows"] = false,
            };
        }

        var obj = new JsonObject();
        foreach (var field in clrType.GetFields(BindingFlags.Public | BindingFlags.Instance))
            obj[field.Name] = DefaultValueFor(field.FieldType);
        foreach (var prop in clrType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop.CanRead && prop.CanWrite && prop.GetIndexParameters().Length == 0)
                obj[prop.Name] = DefaultValueFor(prop.PropertyType);
        }

        return obj;
    }

    private static JsonNode DefaultValueFor(Type type)
    {
        if (type == typeof(f32)) return JsonValue.Create(0f);
        if (type == typeof(i32) || type == typeof(u32) || type == typeof(u16) || type == typeof(u8)) return JsonValue.Create(0);
        if (type == typeof(bool)) return JsonValue.Create(false);
        if (type == typeof(Vector3)) return PrefabDocument.WriteVec3(Vector3.Zero);
        if (type == typeof(Quaternion)) return PrefabDocument.WriteQuat(Quaternion.Identity);
        if (type.IsEnum) return JsonValue.Create(Enum.GetNames(type).FirstOrDefault() ?? "");
        if (type == typeof(AssetId)) return JsonValue.Create("");
        return JsonValue.Create("");
    }

    public static Vector3 ToEulerDegrees(Quaternion q)
    {
        var sinp = 2f * (q.W * q.X - q.Z * q.Y);
        var pitch = MathF.Abs(sinp) >= 1f ? MathF.CopySign(MathF.PI / 2f, sinp) : MathF.Asin(sinp);
        var yaw = MathF.Atan2(2f * (q.W * q.Y + q.X * q.Z), 1f - 2f * (q.X * q.X + q.Y * q.Y));
        var roll = MathF.Atan2(2f * (q.W * q.Z + q.X * q.Y), 1f - 2f * (q.X * q.X + q.Z * q.Z));
        const f32 rad2Deg = 180f / MathF.PI;
        return new Vector3(pitch * rad2Deg, yaw * rad2Deg, roll * rad2Deg);
    }

    public static Quaternion FromEulerDegrees(Vector3 eulerDeg)
    {
        const f32 deg2Rad = MathF.PI / 180f;
        return Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(
            eulerDeg.Y * deg2Rad, eulerDeg.X * deg2Rad, eulerDeg.Z * deg2Rad));
    }
}
