using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Common.Networking.Rpc;

/// <summary>
/// Process-wide catalog of generated descriptors. Generated code registers into it from a module initializer.
/// </summary>
public static class RpcSystemDescriptors
{
    private static readonly ConcurrentDictionary<Type, IRpcSystemDescriptor> ByType = new();

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void Register(IRpcSystemDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ByType.TryAdd(descriptor.SystemType, descriptor);
    }

    public static IRpcSystemDescriptor Get<TSystem>() where TSystem : IRpcSystem => Get(typeof(TSystem));

    public static IRpcSystemDescriptor Get(Type systemType)
    {
        if (ByType.TryGetValue(systemType, out var descriptor))
            return descriptor;

        // Module initializers only run once code in their module runs; make sure it has.
        RuntimeHelpers.RunModuleConstructor(systemType.Module.ModuleHandle);
        if (ByType.TryGetValue(systemType, out descriptor))
            return descriptor;

        throw new InvalidOperationException(
            $"'{systemType.FullName}' has no generated RPC descriptor. Mark it with [RpcSystem] and make sure the project references AjivaGenerator as an analyzer.");
    }
}

/// <summary>This side calls <see cref="Descriptor"/> on the peer (registered by the generated <c>Add{Name}Proxy()</c>).</summary>
public sealed record RpcProxyRegistration(IRpcSystemDescriptor Descriptor);

/// <summary>This side implements <see cref="Descriptor"/> with <see cref="Implementation"/> (registered by <c>AddAsRpcSystem</c>).</summary>
public sealed record RpcImplementationRegistration(IRpcSystemDescriptor Descriptor, IRpcSystem Implementation);
