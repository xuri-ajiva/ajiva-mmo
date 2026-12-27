using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Threading.Channels;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using WebGpuSharp;

namespace Engine.Editor.Shaders;

/// <summary>
/// Compiles shaders from their C# sources: as a hosted service on each change of them, or when
/// <see cref="ReloadChangedAsync"/> is called. Serves those of the build while their sources are the same.
/// </summary>
[RequiresUnreferencedCode("Calls System.Runtime.Loader.AssemblyLoadContext.LoadFromStream(Stream)")]
public sealed class ShaderReloadManager : IHostedService, IShaderManager, IDisposable
{
    private const string Files = "*.wgsl.cs";

    private readonly ILogger<ShaderReloadManager> _logger;
    private readonly IShaderReloadListener? _listener;
    private readonly GpuContextHost _gpuHost;
    private readonly string _folder;
    private readonly string _globalUsings;

    // Read by render threads, replaced by reloads.
    private readonly ConcurrentDictionary<string, IWgslShader> _shaders = [];
    private readonly CompiledShaderManager _compiled = new();

    private readonly MemoryStream _assemblyStream = new();
    private readonly AssemblyLoadContext _assemblyLoadContext = new(nameof(ShaderReloadManager), true);
    private ShaderCompiler? _compiler;
    private u32 _counter;

    // One shader file is checked at a time: reloads and ValidateShaderFilesAsync share the compiler and the assembly
    // stream, and publish results in order.
    private readonly SemaphoreSlim _checkLock = new(1, 1);

    // Latest result per shader file and the key of the sources it came from. Written under _checkLock, read by the
    // editor through the snapshot.
    private readonly ConcurrentDictionary<string, (string Key, ShaderValidationResult Result)> _fileResults =
        new(StringComparer.OrdinalIgnoreCase);

    private volatile ShaderValidationResult[] _fileResultsSnapshot = [];

    // The files each shader imports. Imports can't import others.
    private readonly ConcurrentDictionary<string, string[]> _imports = new(StringComparer.OrdinalIgnoreCase);

    // Under _reloadLock: the key of the sources each shader was last compiled from, by the build or here, and what is
    // wrong with those that failed.
    private readonly SemaphoreSlim _reloadLock = new(1, 1);
    private readonly Dictionary<string, string> _handled = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ShaderValidationResult> _failed = new(StringComparer.OrdinalIgnoreCase);

    // When the oldest change was seen that no reload has looked at yet.
    private readonly Channel<i64> _changes = Channel.CreateBounded<i64>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    private readonly CancellationTokenSource _stopping = new();
    private FileSystemWatcher? _watcher;
    private Task _run = Task.CompletedTask;

    /// <param name="environment">Its content root is the <c>Data</c> folder of the sources.</param>
    public ShaderReloadManager(IHostEnvironment environment, GpuContextHost gpuHost, ILogger<ShaderReloadManager> logger,
        IShaderReloadListener? listener = null)
    {
        _listener = listener;
        _gpuHost = gpuHost;
        _logger = logger;
        var repository = Path.GetFullPath(Path.Combine(environment.ContentRootPath, ".."));
        _folder = Path.Combine(repository, "Engine", "Client", "Renderer", "Wgsl");
        _globalUsings = Path.Combine(repository, "Engine", "GlobalUsings.cs");

        var built = BuiltSources();
        foreach (var shader in _compiled.Shaders)
        {
            if (string.IsNullOrEmpty(shader.ShaderSourceFile)) continue;
            var path = PathOf(shader.ShaderSourceFile);
            SetImports(path, shader);
            _handled[path] = KeyOf(path, built);
        }
    }

    /// <summary>Every shader of this build, each in the version this process uses now.</summary>
    public IReadOnlyList<IWgslShader> CurrentShaders =>
        [.. _compiled.Shaders.Select(shader => _shaders.GetValueOrDefault(shader.GetType().Name, shader))];

    /// <summary>
    /// The latest result per shader file, ordered by name: from reloads, including failed compilations, and from
    /// <see cref="ValidateShaderFilesAsync"/>.
    /// </summary>
    public IReadOnlyList<ShaderValidationResult> ShaderFileResults => _fileResultsSnapshot;

    public T GetCurrentShader<T>() where T : IWgslShader
    {
        var name = typeof(T).Name;
        if (typeof(T).IsInterface)
        {
            name = name[1..];
        }

        return _shaders.TryGetValue(name, out var shader) ? (T)shader : _compiled.GetCurrentShader<T>();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _watcher = new FileSystemWatcher(_folder) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName, Filter = Files };
        _watcher.Changed += (_, _) => _changes.Writer.TryWrite(Stopwatch.GetTimestamp());
        _watcher.Renamed += (_, _) => _changes.Writer.TryWrite(Stopwatch.GetTimestamp()); // Many programs save by replacing the file.
        _watcher.Error += (_, e) => _logger.LogError(e.GetException(), "Watching {Folder} failed", _folder);
        _watcher.EnableRaisingEvents = true;
        _logger.LogInformation("Watching the shaders in {Folder}", _folder);

        var code = HotReload.Version; // Before listening, or a change in between would be missed.
        HotReload.Listen(_changes.Writer);
        _changes.Writer.TryWrite(Stopwatch.GetTimestamp()); // They may have changed since the build.
        _run = Task.Run(() => RunAsync(code, _stopping.Token), cancellationToken);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        HotReload.Leave(_changes.Writer);
        _watcher?.Dispose();
        await _stopping.CancelAsync();
        try
        {
            await _run;
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _stopping.Dispose();
    }

    private async Task RunAsync(i32 code, CancellationToken token)
    {
        await foreach (var changedAt in _changes.Reader.ReadAllAsync(token))
        {
            try
            {
                if (HotReload.Version is var current && current != code)
                {
                    code = current;
                    RenewShaders();
                }

                await ReloadChangedAsync(changedAt, token);
            }
            catch (IOException e)
            {
                // The program that writes it isn't done, and there is another event when it is.
                _logger.LogDebug(e, "A shader file can't be read yet");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogError(e, "Reloading shaders failed");
            }
        }
    }

    /// <summary>Whatever was set up with a shader is set up again when it meets another object, now with the changed code.</summary>
    private void RenewShaders()
    {
        foreach (var shader in CurrentShaders)
            _shaders[shader.GetType().Name] = (IWgslShader)Activator.CreateInstance(shader.GetType())!;
        _logger.LogInformation("The code has changed; pipelines are set up again");
    }

    /// <summary>
    /// Compiles the shaders whose file, or one it imports, has changed since they were compiled, and swaps in those that
    /// are valid.
    /// </summary>
    /// <param name="changedAt">When the change was seen, as a <see cref="Stopwatch"/> timestamp.</param>
    /// <returns>What is wrong with the files as they are now; those shaders stay as they were before.</returns>
    public async Task<IReadOnlyList<ShaderValidationResult>> ReloadChangedAsync(i64 changedAt,
        CancellationToken token = default)
    {
        await _reloadLock.WaitAsync(token);
        try
        {
            var swapped = false;
            var sources = await ReadSourcesAsync(token);
            foreach (var path in sources.Where(source => source.Value.IsShader).Select(source => source.Key))
            {
                // A shader that imports other files than before is compiled once more, with those as they are on disk.
                while (KeyOf(path, sources) is var key && _handled.GetValueOrDefault(path) != key)
                {
                    var (shader, result) = await CheckFileAsync(path, key, _assemblyLoadContext, token);
                    _handled[path] = key;
                    if (shader is null || !result.IsValid)
                    {
                        _failed[path] = result;
                        _logger.LogError("Shader {Name} failed, keeping the current shader", result.ShaderName);
                        foreach (var line in result.Describe()) _logger.LogError("{ShaderMessage:l}", line);
                        break;
                    }

                    _failed.Remove(path);
                    _shaders[shader.GetType().Name] = shader;
                    SetImports(path, shader);
                    _logger.LogInformation("Swapped in shader {Name}", result.ShaderName);
                    swapped = true;
                }
            }

            if (swapped) _listener?.OnShaderReloaded(CurrentShaders, changedAt);
            return [.. _failed.Values];
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    /// <summary>
    /// Compiles and validates the shader files the way a reload does, without swapping any of them in, so the results
    /// reflect the files on disk rather than the shaders in use.
    /// </summary>
    /// <param name="force">Also recheck files whose source has not changed since their last result.</param>
    public async Task<IReadOnlyList<ShaderValidationResult>> ValidateShaderFilesAsync(bool force = false,
        CancellationToken cancellationToken = default)
    {
        var sources = await ReadSourcesAsync(cancellationToken);
        var context = new AssemblyLoadContext(nameof(ValidateShaderFilesAsync), isCollectible: true);
        try
        {
            foreach (var path in sources.Where(source => source.Value.IsShader).Select(source => source.Key))
            {
                var key = KeyOf(path, sources);
                if (force || !_fileResults.TryGetValue(path, out var cached) || cached.Key != key)
                    await CheckFileAsync(path, key, context, cancellationToken);
            }
        }
        finally
        {
            context.Unload();
        }

        await _checkLock.WaitAsync(cancellationToken);
        try
        {
            foreach (var path in _fileResults.Keys)
                if (!sources.ContainsKey(path)) _fileResults.TryRemove(path, out _);
            PublishResults();
        }
        finally
        {
            _checkLock.Release();
        }

        return ShaderFileResults;
    }

    private readonly record struct Source(string Hash, bool IsShader);

    private async Task<Dictionary<string, Source>> ReadSourcesAsync(CancellationToken token)
    {
        var sources = new Dictionary<string, Source>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.GetFiles(_folder, Files))
        {
            var text = await File.ReadAllBytesAsync(path, token);
            sources[path] = new Source(Convert.ToHexString(SHA256.HashData(text)),
                text.AsSpan().IndexOf("[GenerateShader"u8) >= 0);
        }

        return sources;
    }

    /// <summary>The sources this build was made from. Its debug symbols hold their hashes; without them all count as changed.</summary>
    private Dictionary<string, Source> BuiltSources()
    {
        var sources = new Dictionary<string, Source>(StringComparer.OrdinalIgnoreCase);
        var assembly = typeof(IWgslShader).Assembly.Location;
        using var image = new PEReader(File.OpenRead(assembly));
        if (!image.TryOpenAssociatedPortablePdb(assembly, path => File.Exists(path) ? File.OpenRead(path) : null,
                out var symbols, out _)) return sources;
        using (symbols)
        {
            var reader = symbols!.GetMetadataReader();
            foreach (var handle in reader.Documents)
            {
                var document = reader.GetDocument(handle);
                sources[PathOf(reader.GetString(document.Name))] =
                    new Source(Convert.ToHexString(reader.GetBlobBytes(document.Hash)), IsShader: false);
            }
        }

        return sources;
    }

    /// <summary>Tells apart every state of a shader's file and those it imports.</summary>
    private string KeyOf(string path, Dictionary<string, Source> sources) => string.Join(' ',
        _imports.GetValueOrDefault(path, []).Prepend(path).Select(file => sources.GetValueOrDefault(file).Hash));

    private void SetImports(string path, IWgslShader shader) => _imports[path] =
        [.. shader.ShaderImportFiles.Select(PathOf).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Where the source file is here; the build may have seen it elsewhere.</summary>
    private string PathOf(string builtFrom) => Path.Combine(_folder, Path.GetFileName(builtFrom));

    private async Task<(IWgslShader? Shader, ShaderValidationResult Result)> CheckFileAsync(string path, string key,
        AssemblyLoadContext context, CancellationToken cancellationToken)
    {
        var source = await File.ReadAllTextAsync(path, cancellationToken);
        var imports = new List<SyntaxTree>();
        foreach (var import in _imports.GetValueOrDefault(path, []))
            if (File.Exists(import))
                imports.Add(CSharpSyntaxTree.ParseText(await File.ReadAllTextAsync(import, cancellationToken), path: import,
                    cancellationToken: cancellationToken));

        await _checkLock.WaitAsync(cancellationToken);
        try
        {
            var (shader, errors) = CompileShader(path, source, imports, context);
            var result = shader is null
                ? ShaderValidationResult.CompileFailed(Path.GetFileName(path).Replace(".wgsl.cs", ""), path, errors)
                : await new ShaderValidator(_gpuHost.Context.Device).ValidateAsync(shader, cancellationToken);
            _fileResults[path] = (key, result);
            PublishResults();
            return (shader, result);
        }
        finally
        {
            _checkLock.Release();
        }
    }

    private ShaderCompiler GetOrCreateCompiler() =>
        _compiler ??= new ShaderCompiler([CSharpSyntaxTree.ParseText(File.ReadAllText(_globalUsings))]);

    private void PublishResults() => _fileResultsSnapshot =
    [
        .. _fileResults.Values.Select(entry => entry.Result)
            .OrderBy(result => result.ShaderName, StringComparer.Ordinal)
    ];

    /// <returns>A new instance of the compiled shader, or null and the errors when compiling failed.</returns>
    [RequiresAssemblyFiles]
    private (IWgslShader? Shader, IReadOnlyList<ShaderMessage> Errors) CompileShader(string fullPath, string source,
        IReadOnlyList<SyntaxTree> importedTrees, AssemblyLoadContext context)
    {
        var start = Stopwatch.GetTimestamp();
        _assemblyStream.SetLength(0);
        var result = GetOrCreateCompiler().Compile(nameof(ShaderReloadManager) + _counter++, fullPath, source,
            _assemblyStream, importedTrees);
        _logger.LogDebug("Generated shader code in {ElapsedTime:F1}ms", result.GeneratorTime.TotalMilliseconds);

        // Generator errors fail the build too, so they fail a reload even when the C# compiled.
        ShaderMessage[] errors =
        [
            .. result.GeneratorDiagnostics.Concat(result.Diagnostics)
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Select(diagnostic => ToMessage(diagnostic, fullPath))
        ];
        if (!result.Success || errors.Length > 0)
            return (null, errors);

        _assemblyStream.Position = 0;
        var shaderType = context.LoadFromStream(_assemblyStream).DefinedTypes
            .FirstOrDefault(t => typeof(IWgslShader).IsAssignableFrom(t));
        if (shaderType?.DeclaredConstructors.FirstOrDefault() is not { } ctor)
            return (null, [
                new ShaderMessage(CompilationMessageType.Error,
                    "The compiled file has no constructible IWgslShader type", 0, 0, 0)
            ]);

        _logger.LogInformation("Compiled shader {FullPath} in {ElapsedTime:F1}ms", fullPath,
            Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        return ((IWgslShader)ctor.Invoke(null), []);
    }

    /// <summary>A compiler diagnostic as a message on the shader file's line; elsewhere (generated code) unmapped.</summary>
    private static ShaderMessage ToMessage(Diagnostic diagnostic, string fullPath)
    {
        var span = diagnostic.Location.GetLineSpan();
        return string.Equals(span.Path, fullPath, StringComparison.OrdinalIgnoreCase)
            ? new ShaderMessage(CompilationMessageType.Error, $"{diagnostic.Id}: {diagnostic.GetMessage()}", 0, 0,
                span.StartLinePosition.Line + 1)
            : new ShaderMessage(CompilationMessageType.Error, diagnostic.ToString(), 0, 0, 0);
    }
}
