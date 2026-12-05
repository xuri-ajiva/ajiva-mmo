using System.Diagnostics;
using System.Globalization;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>
/// A <c>cook</c> command on the asset server resource: runs the editor's cook command against it, publishing over
/// Link. From the dashboard it asks for its arguments; from a terminal it is
/// <c>aspire resource assets cook --path Client/resources/Props</c>. Its output goes to the asset server's console log.
/// </summary>
internal static class AssetCooking
{
    private const string EditorProject = "Client.Editor/Client.Editor.csproj";

    /// <param name="address">Where the asset server listens, as the cook connects to it.</param>
    public static IResourceBuilder<T> WithCookCommand<T>(this IResourceBuilder<T> assets,
        IResourceBuilder<ParameterResource> linkTokenKey, string address) where T : IResource
    {
        var repoRoot = Path.GetFullPath(Path.Combine(assets.ApplicationBuilder.AppHostDirectory, ".."));
        return assets.WithCommand("cook", "Cook", context => CookAsync(context, repoRoot, linkTokenKey.Resource, address),
            new CommandOptions
            {
                Description = "Cook a prefab folder, a prefab or a model and publish it to this asset server. " +
                              "Runs the editor as last built.",
                IconName = "BoxArrowUp",
                Arguments =
                [
                    new InteractionInput
                    {
                        Name = "path", Label = "Path", InputType = InputType.Text, Required = true,
                        Value = "Client/resources/Props",
                        Description = "A folder of *.prefab.json, a prefab or a model, relative to the repository.",
                    },
                    new InteractionInput
                    {
                        Name = "source", Label = "Source folder", InputType = InputType.Text,
                        Description = "Where model files are keyed from. Required for a model; prefabs default to their folder.",
                    },
                    new InteractionInput
                    {
                        Name = "scale", Label = "Scale", InputType = InputType.Number, Value = "1",
                    },
                    new InteractionInput
                    {
                        Name = "bc7", Label = "BC7 level (0-4)", InputType = InputType.Number, Value = "1",
                    },
                ],
                UpdateState = context => context.ResourceSnapshot.State?.Text == KnownResourceStates.Running
                    ? ResourceCommandState.Enabled
                    : ResourceCommandState.Disabled,
            });
    }

    private static async Task<ExecuteCommandResult> CookAsync(ExecuteCommandContext context, string repoRoot,
        ParameterResource linkTokenKey, string address)
    {
        var logger = context.Services.GetRequiredService<ResourceLoggerService>().GetLogger(context.ResourceName);
        var path = Path.GetFullPath(context.Arguments.GetString("path") ?? "", repoRoot);
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["Link__TokenKey"] = await linkTokenKey.GetValueAsync(context.CancellationToken);
        List<string> arguments =
            ["run", "--project", EditorProject, "--no-build", "--no-launch-profile", "--", "cook", path, "--server", address];
        if (context.Arguments.GetString("source") is { Length: > 0 } source)
            arguments.AddRange("--source", Path.GetFullPath(source, repoRoot));
        foreach (var option in (string[])["scale", "bc7"])
        {
            if (context.Arguments.GetString(option) is { Length: > 0 } value) arguments.AddRange($"--{option}", value);
        }

        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        logger.LogInformation("Cook: dotnet {Arguments}", string.Join(' ', start.ArgumentList));
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start dotnet.");
        string? last = null;
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not { Length: > 0 } line) return;
            last = line;
            logger.LogInformation("Cook: {Line}", line);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is { Length: > 0 } line) logger.LogWarning("Cook: {Line}", line);
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(context.CancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        var summary = last ?? "no output";
        return process.ExitCode == 0
            ? CommandResults.Success()
            : CommandResults.Failure(string.Create(CultureInfo.InvariantCulture,
                $"Exit code {process.ExitCode}: {summary}"));
    }
}
