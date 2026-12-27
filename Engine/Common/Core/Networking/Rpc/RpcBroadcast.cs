using Engine.Common.Core.Rpc;
using Engine.Interception;
using Microsoft.Extensions.Logging;

namespace Engine.Common.Core.Networking.Rpc;

/// <summary>Tells many connections the same, and serializes it only once. For one thread at a time.</summary>
/// <param name="registry">Must have the proxy for <typeparamref name="TSystem"/> (<c>Add{Name}Proxy()</c>).</param>
[ExcludeFromInterception]
public sealed class RpcBroadcast<TSystem>(RpcSystemRegistry registry, ILogger logger) where TSystem : IRpcSystem
{
    private readonly RpcCallBuffer<TSystem> _buffer = new(registry);

    /// <summary>Those that are leaving or don't implement <typeparamref name="TSystem"/> are left out.</summary>
    /// <param name="call">Makes one call.</param>
    /// <returns>How many were told.</returns>
    public i32 Tell(IEnumerable<IRpcContext> connections, Action<TSystem> call)
    {
        _buffer.Clear();
        call(_buffer.Proxy);
        var told = 0;
        foreach (var connection in connections)
        {
            try
            {
                connection.StreamHandler.GetStreamFor<TSystem>().WriteMessages([_buffer.Last]);
                told++;
            }
            catch (RpcException e) when (e is RpcConnectionClosedException or RpcSystemNotAvailableException)
            {
                logger.LogDebug(e, "{Connection} can't be told", connection);
            }
        }

        return told;
    }
}
