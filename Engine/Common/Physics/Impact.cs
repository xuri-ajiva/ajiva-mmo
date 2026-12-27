using System.Numerics;

namespace Engine.Common.Physics;

/// <summary>Two bodies that hit each other, at least one of them dynamic; see <see cref="PhysicsWorld.Impacts"/>.</summary>
/// <param name="At">Where they met first, in the world.</param>
/// <param name="Speed">How fast they approached there, in m/s.</param>
public readonly record struct Impact(BodyId A, BodyId B, Vector3 At, f32 Speed);
