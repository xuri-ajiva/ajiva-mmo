using Engine.Interception;
using System.Collections;
using System.ComponentModel;
using System.Text;

namespace Engine.Common.Core.Networking.Rpc;

public static class RpcLimits
{
    /// <summary>
    /// Largest payload a single call may carry unless its system sets <see cref="RpcSystemAttribute.MaxPayloadBytes"/>.
    /// Bigger frames are a protocol error.
    /// </summary>
    public const i32 DefaultMaxPayloadBytes = 64 * 1024 * 1024;

    /// <summary>Highest <see cref="RpcSystemAttribute.MaxPayloadBytes"/> a system may set; payload buffers are arrays.</summary>
    public const i32 MaxPayloadBytesCap = 1024 * 1024 * 1024;
}

/// <summary>Used by generated proxies.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[ExcludeFromInterception]
public static class RpcSender
{
    public static void Send<TSystem>(IRpcContext context, u16 methodId, scoped ref SerializedMessage message)
        where TSystem : IRpcSystem
    {
        context.StreamHandler.GetStreamFor<TSystem>().WriteMessage(methodId, ref message);
    }
}

/// <summary>Formats decoded arguments for <see cref="IRpcSystemDescriptor.DispatchDebug"/>.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[ExcludeFromInterception]
public static class RpcDebug
{
    private const i32 MaxItems = 16;

    public static string Format(object? value)
    {
        switch (value)
        {
            case null:
                return "null";
            case string s:
                return "\"" + s + "\"";
            case IEnumerable enumerable:
            {
                var sb = new StringBuilder("[");
                var count = 0;
                foreach (var item in enumerable)
                {
                    if (count < MaxItems)
                    {
                        if (count > 0) sb.Append(", ");
                        sb.Append(item is IEnumerable and not string ? "[...]" : Format(item));
                    }

                    count++;
                }

                if (count > MaxItems) sb.Append($", ... ({count} total)");
                return sb.Append(']').ToString();
            }
            default:
                return value.ToString() ?? "";
        }
    }
}
