using System.Numerics;
using Engine.Editor.Assets;
using Engine.Editor.Documents;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using Engine.Server.Core.Assets.Cooking;
using Engine.Server.Core.Management;
using Xunit;

namespace Tests.Editor;

public sealed class ComponentInspectorTests
{
    private static readonly ComponentReader Reader = new(reference => AssetPreviewResolver.Resolve(reference));

    /// <summary>A live component becomes fields and what is sent back is read from them, so nothing may be lost on the way.</summary>
    [Fact]
    public void A_component_survives_being_shown_as_fields()
    {
        var mesh = AssetId.FromKey("a/mesh/0/b");
        Same(new Position(new Vector3(1.5f, -2, 300)) { Level = 2 });
        Same(new Rotation(Quaternion.Identity));
        Same(new RigidBody { Type = BodyType.Dynamic, Shape = ColliderShape.Capsule, Size = new Vector3(1, 2, 0), Material = SurfaceMaterial.Metal });
        Same(new Renderable { Mesh = mesh });
        Same(new PointLight { Color = Vector3.One, Intensity = 0.1f, Radius = 7, CastShadows = true });
        Same(new Animator { Clip = mesh, Speed = 1, Loop = true });

        static void Same<T>(T component) where T : struct, IEcsComponent<T> =>
            Assert.Equal(component, Read(ComponentTypes.Get<T>(), ComponentInspector.ToJson(component, _ => null)));
    }

    [Fact]
    public void Every_component_that_can_be_added_starts_readable()
    {
        var added = ComponentTypes.All.Where(type => LiveEdits.WhyNotSet(type) is null && ComponentInspector.CanEdit(type.ClrType)).ToArray();
        Assert.Contains(ComponentTypes.Get<PointLight>(), added);
        foreach (var type in added) Assert.IsType(type.ClrType, Read(type, ComponentInspector.CreateDefaultJson(type.ClrType)));
        Assert.False(ComponentInspector.CanEdit(typeof(LoosePart)));
    }

    private static object Read(ComponentType type, System.Text.Json.Nodes.JsonObject fields) =>
        type.FromData(Reader.Read([new(type.Name, fields)], type.Name)[0].Data);
}
