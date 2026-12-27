using System.Numerics;

namespace Engine.Common.Physics;

/// <summary>A group of a structure's pieces that came loose and moves as one dynamic body.</summary>
/// <param name="Pieces">In the structure's frame, as the body's shape has them; place them with the body's transform.</param>
public sealed record LooseBody(BodyId Body, ConvexHull[] Pieces);

/// <summary>
/// A <see cref="Structure"/> in a <see cref="PhysicsWorld"/>: what still stands is one static body of its pieces, and
/// each group that comes loose becomes a dynamic body of its own.
/// </summary>
public sealed class StructureBody
{
    private readonly PhysicsWorld _world;
    private readonly PhysicsMaterial _material;
    private readonly List<LooseBody> _loose = [];

    public StructureBody(PhysicsWorld world, Structure structure, RigidTransform transform, PhysicsMaterial material)
    {
        _world = world;
        _material = material;
        Structure = structure;
        Transform = transform;
        RebuildStanding();
    }

    public Structure Structure { get; }

    /// <summary>Where the structure is: its pieces' frame in the world.</summary>
    public RigidTransform Transform { get; }

    /// <summary>The static body of what stands; none once nothing does.</summary>
    public BodyId Standing { get; private set; }

    /// <summary>The pieces of <see cref="Standing"/>, in the structure's frame; a new array after every change.</summary>
    public ConvexHull[] StandingPieces { get; private set; } = [];

    /// <summary>Every group that came loose, newest last.</summary>
    public IReadOnlyList<LooseBody> Loose => _loose;

    /// <summary>Cuts the convex <paramref name="tool"/>, placed at <paramref name="toolInWorld"/>, out of what stands.</summary>
    public StructureCut Cut(ConvexHull tool, in RigidTransform toolInWorld)
    {
        var local = Transform.Inverse.Child(toolInWorld);
        return Apply(Structure.Cut(HullCutter.PlanesOf(tool, local), tool.ComputeBounds(local)));
    }

    /// <summary>Slices what stands along a plane given in world space.</summary>
    public StructureCut Slice(CutPlane worldPlane)
    {
        var normal = Transform.RotateInverse(worldPlane.Normal);
        var point = Transform.ApplyInverse(worldPlane.Normal * worldPlane.Offset);
        return Apply(Structure.Slice(CutPlane.Through(point, normal)));
    }

    /// <summary>Takes the structure and everything that came loose from it out of the world.</summary>
    public void Remove()
    {
        if (_world.IsValid(Standing)) _world.DestroyBody(Standing);
        Standing = BodyId.None;
        StandingPieces = [];
        foreach (var loose in _loose)
            if (_world.IsValid(loose.Body)) _world.DestroyBody(loose.Body);
        _loose.Clear();
    }

    private StructureCut Apply(StructureCut cut)
    {
        foreach (var group in cut.Loose)
        {
            var pieces = Structure.Centered([.. group.Select(i => Structure.Pieces[i]!.Hull)], out var center);
            var body = _world.CreateBody(new BodyDesc(Shape(pieces))
            {
                Position = Transform.Apply(center),
                Rotation = Transform.Rotation,
                Material = _material,
            });
            _loose.Add(new LooseBody(body, pieces));
            Structure.Detach(group);
        }

        if (cut.Removed.Count > 0) RebuildStanding();
        return cut;
    }

    private void RebuildStanding()
    {
        if (_world.IsValid(Standing)) _world.DestroyBody(Standing); // wakes what rested on it
        Standing = BodyId.None;
        var pieces = Structure.Pieces.Where(p => p is not null).Select(p => p!.Hull).ToArray();
        StandingPieces = pieces;
        if (pieces.Length == 0) return;
        Standing = _world.CreateBody(new BodyDesc(Shape(pieces))
        {
            Type = BodyType.Static,
            Position = Transform.Position,
            Rotation = Transform.Rotation,
            Material = _material,
        });
    }

    private static CompoundShape Shape(ConvexHull[] pieces) =>
        new([.. pieces.Select(p => new CompoundChild(p, RigidTransform.Identity))]);
}
