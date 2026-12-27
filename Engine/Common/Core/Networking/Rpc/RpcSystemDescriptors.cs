using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Engine.Common.Core.Networking.Rpc;

/// <summary>
/// Process-wide catalog of generated descriptors. Generated code registers into it from a module initializer.
/// </summary>
public static class RpcSystemDescriptors
{
    private static readonly ConcurrentDictionary<Type, IRpcSystemDescriptor> ByType = new();
    private static readonly ConcurrentDictionary<RpcSystemId, IRpcSystemDescriptor> ById = new();

    /// <exception cref="InvalidOperationException">
    /// Another system already has this <see cref="IRpcSystemDescriptor.SystemId"/>, or the id doesn't match the
    /// signature (the generator and <see cref="RpcSystemId.FromSignature"/> disagree).
    /// </exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void Register(IRpcSystemDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var existing = ById.GetOrAdd(descriptor.SystemId, descriptor);
        if (existing != descriptor && existing.SystemSignature != descriptor.SystemSignature)
            throw new InvalidOperationException(
                $"RPC systems '{existing.SystemType}' and '{descriptor.SystemType}' have the same system id {descriptor.SystemId}. " +
                "Bump the version of one of them or change one of its methods.");
        if (RpcSystemId.FromSignature(descriptor.SystemSignature) != descriptor.SystemId)
            throw new InvalidOperationException(
                $"RPC system '{descriptor.SystemType}' has id {descriptor.SystemId}, but its signature hashes to " +
                $"{RpcSystemId.FromSignature(descriptor.SystemSignature)}; the generator and RpcSystemId.FromSignature disagree.");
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
