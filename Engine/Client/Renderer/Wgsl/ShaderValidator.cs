using System.Text;
using WebGpuSharp;

namespace Engine.Client.Renderer.Wgsl;

/// <summary>
/// A message from Dawn's WGSL compiler, or a C# compile error. <see cref="Line"/> and <see cref="Column"/> are 1-based
/// positions in the WGSL, 0 when there is none. <see cref="SourceLine"/> is the C# line the WGSL line was generated from, 0 when unknown.
/// </summary>
public readonly record struct ShaderMessage(CompilationMessageType Type, string Text, u64 Line, u64 Column, int SourceLine);

/// <param name="Error">
/// What Dawn's validation error scope caught, or why there is no WGSL to validate (the C# did not compile); null when
/// neither happened.
/// </param>
public sealed record ShaderValidationResult(
    string ShaderName,
    string SourceFile,
    IReadOnlyList<ShaderMessage> Messages,
    string? Error)
{
    public bool IsValid => Error is null && Messages.All(message => message.Type != CompilationMessageType.Error);

    public static ShaderValidationResult CompileFailed(string shaderName, string sourceFile,
        IReadOnlyList<ShaderMessage> errors) =>
        new(shaderName, sourceFile, errors, "the C# shader did not compile");

    /// <summary>One line per message, C# location first where the source map has one, so IDEs can jump to it.</summary>
    public IEnumerable<string> Describe()
    {
        foreach (var message in Messages)
        {
            var source = message.SourceLine > 0 && SourceFile.Length > 0 ? $"{SourceFile}({message.SourceLine}): " : "";
            var wgsl = message.Line > 0 ? $" [{ShaderName}.wgsl:{message.Line}:{message.Column}]" : "";
            yield return $"{source}{message.Type.ToString().ToLowerInvariant()}: {message.Text}{wgsl}";
        }

        if (Error is not null && Messages.All(message => message.Type != CompilationMessageType.Error))
            yield return $"{ShaderName}: {Error}";
    }
}

/// <summary>
/// Compiles WGSL with Dawn's front end (Tint) and collects its messages, so a broken shader is reported before a
/// pipeline is built from it.
/// </summary>
/// <remarks>
/// Safe to call from any thread on a device with <c>ImplicitDeviceSynchronization</c>. Dawn keeps error scopes per
/// thread, so the push, the module creation and the pop happen synchronously on the calling thread.
/// </remarks>
public sealed class ShaderValidator(Device device)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public Task<ShaderValidationResult> ValidateAsync(IWgslShader shader, CancellationToken cancellationToken = default) =>
        ValidateAsync(shader.GetType().Name, shader.ShaderSource, shader.ShaderSourceMap.ToArray(),
            shader.ShaderSourceFile, cancellationToken);

    /// <param name="sourceMap">C# line per WGSL line, as in <see cref="IWgslShader.ShaderSourceMap"/>; may be empty.</param>
    public async Task<ShaderValidationResult> ValidateAsync(string name, string wgsl, int[] sourceMap,
        string sourceFile, CancellationToken cancellationToken = default)
    {
        device.PushErrorScope(ErrorFilter.Validation);
        using var module = device.CreateShaderModuleWGSL(name, new ShaderModuleWGSLDescriptor { Code = wgsl });
        var scope = device.PopErrorScopeAsync();

        // Dawn completes the compilation info on its event thread; leave it before touching the device again.
        var messages = await module.GetCompilationInfoAsync((status, info) => ReadMessages(status, info, sourceMap))
            .WaitAsync(Timeout, cancellationToken)
            .ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var (errorType, error) = await scope.WaitAsync(Timeout, cancellationToken);

        return new ShaderValidationResult(name, sourceFile, messages,
            errorType == ErrorType.NoError ? null : $"{errorType}: {error}");
    }

    private static List<ShaderMessage> ReadMessages(CompilationInfoRequestStatus status, CompilationInfo info,
        int[] sourceMap)
    {
        if (status != CompilationInfoRequestStatus.Success)
            throw new InvalidOperationException($"Dawn returned no compilation info: {status}");

        var messages = new List<ShaderMessage>((int)info.MessageCount);
        foreach (var message in info)
        {
            var line = message.LineNum;
            var sourceLine = line > 0 && line <= (u64)sourceMap.Length ? sourceMap[line - 1] : 0;
            messages.Add(new ShaderMessage(message.Type, Encoding.UTF8.GetString(message.Message), line,
                message.LinePos, sourceLine));
        }

        return messages;
    }
}
