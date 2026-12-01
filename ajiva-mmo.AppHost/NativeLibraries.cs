using System.Diagnostics;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.Logging;

/// <summary>
/// Aspire entry points for <c>native/build.cs</c>, which builds the client's native libraries into the local feed.
/// The tool itself is the source of truth and also runs without Aspire, because IDE and plain <c>dotnet build</c>
/// restores need the packages before any app host exists.
/// </summary>
internal static class NativeLibraries
{
    private static readonly string[] BuildToolArguments = ["run", "native/build.cs", "--"];

    /// <summary>
    /// Adds a <c>natives</c> dashboard resource (started by hand, streams the build log) and an <c>aspire do natives</c>
    /// pipeline step.
    /// </summary>
    public static void AddNativeLibraries(this IDistributedApplicationBuilder builder)
    {
        var repoRoot = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, ".."));

        builder.AddExecutable("natives", "dotnet", repoRoot, BuildToolArguments)
            .WithExplicitStart()
            .ExcludeFromManifest();

        builder.Pipeline.AddStep("natives", context => RunBuildToolAsync(repoRoot, context.Logger,
            context.CancellationToken));
    }

    private static async Task RunBuildToolAsync(string repoRoot, ILogger logger, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in BuildToolArguments) start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start dotnet.");
        process.OutputDataReceived += (_, e) => { if (e.Data is { } line) logger.LogInformation("{Line}", line); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is { } line) logger.LogWarning("{Line}", line); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"native/build.cs failed with exit code {process.ExitCode}.");
    }
}
