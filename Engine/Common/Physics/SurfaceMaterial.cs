namespace Engine.Common.Physics;

/// <summary>Named surfaces that components and level data refer to, so prefabs don't repeat numbers.</summary>
public enum SurfaceMaterial : u16
{
    Default,
    Wood,
    Stone,
    Metal,
    Ice,
    Rubber,
    Glass,
}

public static class SurfaceMaterials
{
    // PROTOTYPE: fixed in code; a real version loads the table as an asset, so designers add surfaces without a build.
    private static readonly PhysicsMaterial[] Table =
    [
        PhysicsMaterial.Default,
        new(Friction: 0.5f, Restitution: 0.1f, Density: 600, SurfaceMaterial.Wood),
        new(Friction: 0.7f, Restitution: 0, Density: 2400, SurfaceMaterial.Stone),
        new(Friction: 0.4f, Restitution: 0.05f, Density: 7800, SurfaceMaterial.Metal),
        new(Friction: 0.02f, Restitution: 0, Density: 900, SurfaceMaterial.Ice),
        new(Friction: 0.9f, Restitution: 0.8f, Density: 1100, SurfaceMaterial.Rubber),
        new(Friction: 0.4f, Restitution: 0.6f, Density: 2500, SurfaceMaterial.Glass),
    ];

    /// <summary>The material for <paramref name="surface"/>; unknown values (from newer data) get the default.</summary>
    public static PhysicsMaterial Get(SurfaceMaterial surface) =>
        (u32)surface < (u32)Table.Length ? Table[(i32)surface] : PhysicsMaterial.Default;
}
