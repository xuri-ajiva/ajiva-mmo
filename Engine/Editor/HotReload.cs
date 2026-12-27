using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection.Metadata;
using System.Threading.Channels;
using Engine.Editor;
using Engine.Client.Renderer.Wgsl;

[assembly: MetadataUpdateHandler(typeof(HotReload))]

namespace Engine.Editor;

/// <summary>
/// Told by the runtime when <c>dotnet watch</c> or a debugger changed the running code. What ran before, like the setup
/// of a pipeline, ran in its old version.
/// </summary>
internal static class HotReload
{
    private static i32 _version;
    private static ImmutableArray<ChannelWriter<i64>> _listeners = [];

    /// <summary>Counts the changes.</summary>
    public static i32 Version => Volatile.Read(ref _version);

    /// <param name="listener">Gets the <see cref="Stopwatch"/> timestamp of each change.</param>
    public static void Listen(ChannelWriter<i64> listener) =>
        ImmutableInterlocked.Update(ref _listeners, (all, added) => all.Add(added), listener);

    public static void Leave(ChannelWriter<i64> listener) =>
        ImmutableInterlocked.Update(ref _listeners, (all, removed) => all.Remove(removed), listener);

    /// <summary>Called by the runtime, which finds it by its name.</summary>
    internal static void UpdateApplication(Type[]? types)
    {
        // A changed shader comes from its source file, sooner than this (ShaderReloadManager).
        if (types is { Length: > 0 } && types.All(type => type.IsAssignableTo(typeof(IWgslShader)))) return;
        Interlocked.Increment(ref _version);
        foreach (var listener in _listeners) listener.TryWrite(Stopwatch.GetTimestamp());
    }
}
