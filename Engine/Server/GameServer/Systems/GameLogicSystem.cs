using Engine.Common.Core.Systems;
using Engine.Server.GameServer;
using Engine.Server.Core;

namespace Engine.Server.GameServer.Systems;

/// <summary>
/// Handles game logic updates and level management
/// </summary>
public class GameLogicSystem(ILogger<GameLogicSystem> logger) : IServerSystem
{
    public Task InitializeAsync(ISystemManager manager, CancellationToken token = default)
    {
        logger.LogInformation("Initializing game logic system");
        return Task.CompletedTask;
    }

    public void Tick(UpdateInfo info)
    {
    }
}