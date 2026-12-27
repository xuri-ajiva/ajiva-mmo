using Engine.Common.Core.Networking.Rpc;
using Microsoft.Extensions.Logging;

namespace Engine.Common.Core.Rpc;

/// <summary>
/// What this process can call (proxies) and serve (implementations). Built once from DI registrations.
/// </summary>
public sealed class RpcSystemRegistry
{
    private readonly Dictionary<Type, IRpcSystemDescriptor> _proxiesByType = [];
    private readonly Dictionary<RpcSystemId, IRpcSystemDescriptor> _proxiesById = [];
    private readonly Dictionary<RpcSystemId, RpcImplementationRegistration> _implementationsById = [];

    public RpcSystemRegistry(ILogger<RpcSystemRegistry> logger,
        IEnumerable<RpcProxyRegistration> proxies,
        IEnumerable<RpcImplementationRegistration> implementations)
    {
        foreach (var proxy in proxies)
        {
            var descriptor = proxy.Descriptor;
            if (_proxiesByType.TryAdd(descriptor.SystemType, descriptor))
            {
                if (!_proxiesById.TryAdd(descriptor.SystemId, descriptor))
                    throw new InvalidOperationException(
                        $"RPC systems '{_proxiesById[descriptor.SystemId].SystemType}' and '{descriptor.SystemType}' have the same system id {descriptor.SystemId}. " +
                        "Bump the version of one of them or change one of its methods.");
            }
        }

        foreach (var implementation in implementations)
        {
            var descriptor = implementation.Descriptor;
            if (!descriptor.SystemType.IsInstanceOfType(implementation.Implementation))
                throw new InvalidOperationException(
                    $"'{implementation.Implementation.GetType()}' does not implement '{descriptor.SystemType}'.");

            if (!_implementationsById.TryAdd(descriptor.SystemId, implementation))
                throw new InvalidOperationException(
                    $"RPC system '{descriptor.SystemType}' has more than one implementation registered " +
                    $"('{_implementationsById[descriptor.SystemId].Implementation.GetType()}' and '{implementation.Implementation.GetType()}').");
        }

        logger.LogDebug("RPC registry: {ProxyCount} callable systems, {ImplementationCount} implemented systems",
            _proxiesById.Count, _implementationsById.Count);
    }

    public IReadOnlyCollection<IRpcSystemDescriptor> Proxies => _proxiesById.Values;
    public IReadOnlyCollection<RpcImplementationRegistration> Implementations => _implementationsById.Values;

    public bool HasProxy(RpcSystemId system) => _proxiesById.ContainsKey(system);
    public bool HasImplementation(RpcSystemId system) => _implementationsById.ContainsKey(system);

    public bool TryGetProxy(RpcSystemId system, out IRpcSystemDescriptor descriptor)
        => _proxiesById.TryGetValue(system, out descriptor!);

    public bool TryGetImplementation(RpcSystemId system, out RpcImplementationRegistration registration)
        => _implementationsById.TryGetValue(system, out registration!);

    /// <summary>The system's name and id for logs, or only its id if this process doesn't know it.</summary>
    public string Describe(RpcSystemId system)
        => _proxiesById.TryGetValue(system, out var proxy) ? $"{proxy.Name} ({system})"
            : _implementationsById.TryGetValue(system, out var implementation) ? $"{implementation.Descriptor.Name} ({system})"
            : system.ToString();

    public TProxy CreateProxy<TProxy>(IRpcContext context) where TProxy : IRpcSystem
    {
        if (_proxiesByType.TryGetValue(typeof(TProxy), out var descriptor))
            return (TProxy)descriptor.CreateProxy(context);

        throw new InvalidOperationException(
            $"No proxy registered for '{typeof(TProxy).Name}'. Register it with the generated services.Add...Proxy() extension.");
    }
}
