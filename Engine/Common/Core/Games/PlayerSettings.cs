namespace Engine.Common.Core.Games;

/// <summary>
/// What the engine does for players. A game that wants something else adds its own to the services, of its server and its
/// client alike.
/// </summary>
public sealed record PlayerSettings
{
    /// <summary>
    /// Players walk or fly by themselves and tell the servers where they are (<see cref="Engine.Common.Core.Rpc.IPlayerInput"/>), which
    /// put a capsule there. Without it the game makes the players' entities and moves them.
    /// </summary>
    public bool MoveThemselves { get; init; } = true;
}
