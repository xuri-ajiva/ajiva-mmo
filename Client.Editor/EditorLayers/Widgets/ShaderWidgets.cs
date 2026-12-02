using System.Numerics;
using Client.Wgsl;
using Hexa.NET.ImGui;

namespace Client.Editor.EditorLayers.Widgets;

/// <summary>
/// Lists the reload manager's latest result per shader file, which hot reload keeps current, and checks the files on
/// disk on request. The compiled-in shaders are covered by <c>ShaderCompilationTests</c>.
/// </summary>
public class ShaderWidgets(ShaderReloadManager shaderManager, ILogger<ShaderWidgets> logger) : IEditorWidget
{
    private static readonly Vector4 Valid = new(.5f, .9f, .5f, 1f);
    private static readonly Vector4 Invalid = new(.9f, .4f, .4f, 1f);

    private bool _windowOpen;
    private Task _validation = Task.CompletedTask;
    private volatile string? _failure;

    public void Render()
    {
        if (!_windowOpen)
            return;

        // End must follow every Begin, also when Begin returns false (collapsed, or a hidden dock tab).
        if (ImGui.Begin("Shader Validation", ref _windowOpen))
            RenderResults();
        ImGui.End();
    }

    private void RenderResults()
    {
        var running = !_validation.IsCompleted;
        ImGui.BeginDisabled(running);
        if (ImGui.Button("Validate changed"))
            StartValidation(force: false);
        ImGui.SameLine();
        if (ImGui.Button("Revalidate all"))
            StartValidation(force: true);
        ImGui.EndDisabled();
        if (running)
        {
            ImGui.SameLine();
            ImGui.Text("Validating...");
        }

        if (_failure is { } failure)
            ImGui.TextColored(Invalid, failure);

        foreach (var result in shaderManager.ShaderFileResults)
        {
            ImGui.TextColored(result.IsValid ? Valid : Invalid, $"{(result.IsValid ? "OK  " : "FAIL")} {result.ShaderName}");
            foreach (var line in result.Describe())
            {
                ImGui.Indent();
                ImGui.TextWrapped(line);
                ImGui.Unindent();
            }
        }
    }

    public void RenderMenu()
    {
        if (!ImGui.BeginMenu("Shaders"))
            return;

        if (ImGui.MenuItem("Validate shaders", string.Empty, false, _validation.IsCompleted))
        {
            _windowOpen = true;
            StartValidation(force: false);
        }

        ImGui.MenuItem("Validation Results", string.Empty, ref _windowOpen);
        ImGui.EndMenu();
    }

    private void StartValidation(bool force)
    {
        _failure = null;
        _validation = Task.Run(async () =>
        {
            try
            {
                var results = await shaderManager.ValidateShaderFilesAsync(force);
                logger.LogInformation("Validated {Count} shader files, {Failed} failed", results.Count,
                    results.Count(result => !result.IsValid));
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Shader validation failed");
                _failure = $"Validation failed: {exception.Message}";
            }
        });
    }
}
