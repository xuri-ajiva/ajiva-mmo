using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;

namespace Engine.Common.Core.Networking.Link.Auth;

/// <summary>
/// The token key of the clusters this user runs on this computer: made once and kept in the user's profile, so that
/// tools started later can publish into a running cluster without being given its key.
/// </summary>
/// <remarks>
/// Servers listen on every network interface and a holder of the key may publish what they load, so it can't be a
/// constant in the source.
/// </remarks>
public static class LocalClusterKey
{
    private static readonly string File =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ajiva-mmo", "link-token-key");

    /// <summary>For who starts a cluster.</summary>
    public static string GetOrCreate() => GetOrCreate(File);

    internal static string GetOrCreate(string file)
    {
        if (Read(file) is { } existing) return existing;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        // Written elsewhere first: another process sees the whole key or none, and all use the one that got there first.
        var temporary = $"{file}.{Guid.NewGuid():N}";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var writer = new StreamWriter(temporary, options))
            writer.Write(Convert.ToHexString(RandomNumberGenerator.GetBytes(LinkTokenSigner.MinKeyBytes)));
        try
        {
            System.IO.File.Move(temporary, file);
        }
        catch (IOException) when (System.IO.File.Exists(file))
        {
            System.IO.File.Delete(temporary);
        }

        return Read(file) ?? throw new InvalidDataException($"{file} is empty.");
    }

    private static string? Read(string file) =>
        System.IO.File.Exists(file) && System.IO.File.ReadAllText(file).Trim() is { Length: > 0 } key ? key : null;

    /// <summary>
    /// For tools: configures the key unless there is one already or an address is on another computer, where it would
    /// only get the connection refused.
    /// </summary>
    public static void UseLocalClusterKey(this IConfiguration configuration, params ReadOnlySpan<string?> addresses) =>
        UseLocalClusterKey(configuration, File, addresses);

    internal static void UseLocalClusterKey(IConfiguration configuration, string file, params ReadOnlySpan<string?> addresses)
    {
        if (configuration[LinkTokenSigner.ConfigurationKey] is { Length: > 0 } || Read(file) is not { } key) return;
        var local = false;
        foreach (var address in addresses)
        {
            if (address is not { Length: > 0 }) continue;
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !uri.IsLoopback) return;
            local = true;
        }

        if (local) configuration[LinkTokenSigner.ConfigurationKey] = key;
    }
}
