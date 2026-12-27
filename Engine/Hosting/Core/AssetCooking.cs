using System.Diagnostics;
using System.Globalization;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Engine.Hosting.Core;

/// <summary>
/// <c>cook</c> and <c>cook-shaders</c> commands on the asset server resource: run the editor's cook command against
/// it, publishing over Link. From the dashboard <c>cook</c> asks for its arguments; from a terminal it is
/// <c>aspire resource assets cook --path Data/Content/Props</c>. Output goes to the asset server's console log.
/// </summary>
internal static class AssetCooking
{
    private const string EditorProject = "Engine/Editor/Editor.csproj";

    /// <param name="repoRoot">What the arguments' paths are relative to.</param>
    /// <param name="address">Where the asset server listens, as the cook connects to it.</param>
    /// <param name="buildConfiguration">Which build of the editor cooks.</param>
    /// <param name="game">Whose content to suggest, and whose components prefabs may have.</param>
    public static IResourceBuilder<T> WithCookCommand<T>(this IResourceBuilder<T> assets, string repoRoot,
        IResourceBuilder<ParameterResource> linkTokenKey, string address, string buildConfiguration, GameDeployment? game) where T : IResource
    {
        var running = (UpdateCommandStateContext context) => context.ResourceSnapshot.State?.Text == KnownResourceStates.Running
            ? ResourceCommandState.Enabled
            : ResourceCommandState.Disabled;
        assets.WithCommand("cook-shaders", "Cook shaders",
            context => RunCookAsync(context, repoRoot, linkTokenKey.Resource, buildConfiguration,
                ["--shaders", "--server", address]),
            new CommandOptions
            {
                Description = "Publish the shaders the editor was built with to this asset server; game clients " +
                              "following it swap them in. Runs the editor as last built.",
                IconName = "PaintBrush",
                UpdateState = running,
            });
        return assets.WithCommand("cook", "Cook", context => CookAsync(context, repoRoot, linkTokenKey.Resource, buildConfiguration, address, game?.ClientModule),
            new CommandOptions
            {
                Description = "Cook a folder of prefabs, levels and sounds, or one such file or a model, and publish it to this asset server. " +
                              "Runs the editor as last built.",
                IconName = "BoxArrowUp",
                Arguments =
                [
                    new InteractionInput
                    {
                        Name = "path", Label = "Path", InputType = InputType.Text, Required = true,
                        Value = game is null ? "Data/Content/Props" : Path.GetRelativePath(repoRoot, game.Content).Replace('\\', '/'),
                        Description = "A folder, a prefab, a level, a sound (*.wav) or a model, relative to the repository.",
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
                UpdateState = running,
            });
    }

    private static Task<ExecuteCommandResult> CookAsync(ExecuteCommandContext context, string repoRoot,
        ParameterResource linkTokenKey, string buildConfiguration, string address, string? gameModule)
    {
        List<string> arguments = [Path.GetFullPath(context.Arguments.GetString("path") ?? "", repoRoot), "--server", address];
        if (context.Arguments.GetString("source") is { Length: > 0 } source)
            arguments.AddRange("--source", Path.GetFullPath(source, repoRoot));
        if (gameModule is not null) arguments.AddRange("--game", gameModule);
        foreach (var option in (string[])["scale", "bc7"])
        {
            if (context.Arguments.GetString(option) is { Length: > 0 } value) arguments.AddRange($"--{option}", value);
        }

        return RunCookAsync(context, repoRoot, linkTokenKey, buildConfiguration, arguments);
    }

    /// <summary>Runs <c>Engine.Editor cook</c> with <paramref name="cookArguments"/> and the cluster's token key.</summary>
    private static async Task<ExecuteCommandResult> RunCookAsync(ExecuteCommandContext context, string repoRoot,
        ParameterResource linkTokenKey, string buildConfiguration, IEnumerable<string> cookArguments)
    {
        var logger = context.Services.GetRequiredService<ResourceLoggerService>().GetLogger(context.ResourceName);
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["Link__TokenKey"] = await linkTokenKey.GetValueAsync(context.CancellationToken);
        foreach (var argument in (string[])["run", "--project", EditorProject, "-c", buildConfiguration, "--no-build", "--no-launch-profile", "--", "cook"])
            start.ArgumentList.Add(argument);
        foreach (var argument in cookArguments) start.ArgumentList.Add(argument);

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
