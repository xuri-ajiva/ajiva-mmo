using Common.Physics;

namespace Client.Game;

/// <summary>Hears what hits what in the client's own physics, such as to play a sound.</summary>
public interface IImpactListener
{
    /// <summary>
    /// Called after each tick, on the update thread and with the world's lock held. Both bodies exist during the call.
    /// </summary>
    void OnImpact(PhysicsWorld physics, in Impact impact);
}
