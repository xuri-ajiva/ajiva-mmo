using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;

namespace Tidepool.Client;

/// <summary>What players look like, from <c>Content/Props/props.obj</c>. The server doesn't care, so it isn't told either.</summary>
public static class Props
{
    private const string Model = "content/props/props";

    private static readonly AssetId Paint = AssetId.FromKey($"{Model}/material/Palette");

    /// <summary>By <see cref="Craft"/>. The number is the mesh's place in the file.</summary>
    private static readonly AssetId[] Crafts =
        [.. new[] { "1/Walker", "2/Skiff", "3/BayBoat", "4/OffshoreBoat" }.Select(mesh => AssetId.FromKey($"{Model}/mesh/{mesh}"))];

    public static Renderable LookOf(Craft craft) => new() { Mesh = Crafts[(i32)craft], Material = Paint };

    /// <summary>In the mesh, whose front is +x.</summary>
    public static Vector3 RodTipOf(Craft craft) => craft switch
    {
        Craft.Skiff => new Vector3(1.25f, 2.13f, 0.28f),
        Craft.BayBoat => new Vector3(1.1f, 3.16f, 0.28f),
        Craft.OffshoreBoat => new Vector3(-0.15f, 3.99f, 0.28f),
        _ => new Vector3(1.8f, 2.4f, 0.28f),
    };

    /// <summary>Metres above the ground at which a name floats.</summary>
    public static f32 HeightOf(Craft craft) => craft switch { Craft.OffshoreBoat => 6, Craft.BayBoat => 3.2f, _ => 2.3f };
}
