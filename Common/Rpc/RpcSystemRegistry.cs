using Common.Networking.Rpc;
using Microsoft.Extensions.Logging;

namespace Common.Rpc;

/// <summary>
/// What this process can call (proxies) and serve (implementations). Built once from DI registrations.
/// </summary>
public sealed class RpcSystemRegistry
{
    private readonly Dictionary<Type, IRpcSystemDescriptor> _proxiesByType = [];
    private readonly Dictionary<string, IRpcSystemDescriptor> _proxiesByHash = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RpcImplementationRegistration> _implementationsByHash = new(StringComparer.Ordinal);

    public RpcSystemRegistry(ILogger<RpcSystemRegistry> logger,
        IEnumerable<RpcProxyRegistration> proxies,
        IEnumerable<RpcImplementationRegistration> implementations)
    {
        foreach (var proxy in proxies)
        {
            var descriptor = proxy.Descriptor;
            if (_proxiesByType.TryAdd(descriptor.SystemType, descriptor))
            {
                if (!_proxiesByHash.TryAdd(descriptor.SystemHash, descriptor))
                    throw new InvalidOperationException(
                        $"RPC systems '{_proxiesByHash[descriptor.SystemHash].SystemType}' and '{descriptor.SystemType}' have the same hash '{descriptor.SystemHash}'.");
            }
        }

        foreach (var implementation in implementations)
        {
            var descriptor = implementation.Descriptor;
            if (!descriptor.SystemType.IsInstanceOfType(implementation.Implementation))
                throw new InvalidOperationException(
                    $"'{implementation.Implementation.GetType()}' does not implement '{descriptor.SystemType}'.");

            if (!_implementationsByHash.TryAdd(descriptor.SystemHash, implementation))
                throw new InvalidOperationException(
                    $"RPC system '{descriptor.SystemType}' has more than one implementation registered " +
                    $"('{_implementationsByHash[descriptor.SystemHash].Implementation.GetType()}' and '{implementation.Implementation.GetType()}').");
        }

        logger.LogDebug("RPC registry: {ProxyCount} callable systems, {ImplementationCount} implemented systems",
            _proxiesByHash.Count, _implementationsByHash.Count);
    }

    public IReadOnlyCollection<IRpcSystemDescriptor> Proxies => _proxiesByHash.Values;
    public IReadOnlyCollection<RpcImplementationRegistration> Implementations => _implementationsByHash.Values;

    public bool HasProxy(string systemHash) => _proxiesByHash.ContainsKey(systemHash);
    public bool HasImplementation(string systemHash) => _implementationsByHash.ContainsKey(systemHash);

    public bool TryGetProxy(string systemHash, out IRpcSystemDescriptor descriptor)
        => _proxiesByHash.TryGetValue(systemHash, out descriptor!);

    public bool TryGetImplementation(string systemHash, out RpcImplementationRegistration registration)
        => _implementationsByHash.TryGetValue(systemHash, out registration!);

    public TProxy CreateProxy<TProxy>(IRpcContext context) where TProxy : IRpcSystem
    {
        if (_proxiesByType.TryGetValue(typeof(TProxy), out var descriptor))
            return (TProxy)descriptor.CreateProxy(context);

        throw new InvalidOperationException(
            $"No proxy registered for '{typeof(TProxy).Name}'. Register it with the generated services.Add...Proxy() extension.");
    }
}
