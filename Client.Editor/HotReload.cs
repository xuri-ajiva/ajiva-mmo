using System.Reflection.Metadata;
using Client.Editor.Shots;

[assembly: MetadataUpdateHandler(typeof(CodeVersion))]

namespace Client.Editor.Shots;

/// <summary>Counts the changes that hot reload (<c>dotnet watch</c>) made to the running code.</summary>
internal static class CodeVersion
{
    private static i32 _current;

    public static i32 Current => Volatile.Read(ref _current);

    /// <summary>Called by the runtime after a change.</summary>
    internal static void UpdateApplication(Type[]? _) => Interlocked.Increment(ref _current);
}
