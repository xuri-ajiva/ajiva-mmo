using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Loader;
using System.Threading.Channels;
using Client.WebGpu;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using WebGpuSharp;

namespace Client.Wgsl;

public interface IShaderManager
{
    T GetCurrentShader<T>() where T : IWgslShader;
}

[RequiresUnreferencedCode("Calls System.Runtime.Loader.AssemblyLoadContext.LoadFromStream(Stream)")]
public class ShaderReloadManager : IHostedService, IShaderManager
{
    private readonly ILogger<ShaderReloadManager> _logger;
    private readonly IShaderReloadListener? _listener;

    // Read by render threads, replaced by the reload thread.
    private readonly ConcurrentDictionary<string, IWgslShader> _shaders = [];
    private readonly CompiledShaderManager _compiled = new();
    private readonly GpuContextHost _gpuHost;
    private readonly FileSystemWatcher _watcher;
    private readonly IConfigurationSection _config;
    private readonly Channel<(string FullPath, i64 ChangedAt)> _shaderChannel;
    private readonly CancellationTokenSource _cancellationTokenSource;
    private readonly MemoryStream _assemblyStream;

    private readonly AssemblyLoadContext _assemblyLoadContext;

    // One shader file is checked at a time: the reload thread and ValidateShaderFilesAsync share the compiler and the
    // assembly stream, and publish results in order.
    private readonly SemaphoreSlim _checkLock = new(1, 1);

    // Latest result per shader file and the source it came from. Written under _checkLock, read by the editor through
    // the snapshot.
    private readonly ConcurrentDictionary<string, (string Source, ShaderValidationResult Result)> _fileResults =
        new(StringComparer.OrdinalIgnoreCase);

    private volatile ShaderValidationResult[] _fileResultsSnapshot = [];

    private Task _shaderTask = Task.CompletedTask;
    private ShaderCompiler? _compiler;
    private u32 _counter = 0;
    private readonly string _watcherPath;
    // 1-hop dependency maps between shader files and the [GenerateWgsl] files they directly import.
    private readonly Dictionary<string, string[]> _shaderImports = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _importDependents = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every shader of this build, each in the version this process uses now.</summary>
    public IReadOnlyList<IWgslShader> CurrentShaders =>
        [.. _compiled.Shaders.Select(shader => _shaders.GetValueOrDefault(shader.GetType().Name, shader))];

    public T GetCurrentShader<T>() where T : IWgslShader
    {
        var name = typeof(T).Name;
        if (typeof(T).IsInterface)
        {
            name = name[1..];
        }

        if (_shaders.TryGetValue(name, out var shader))
        {
            return (T)shader;
        }

        // find deriving type
        var type = typeof(T).Assembly.DefinedTypes
            .FirstOrDefault(t => typeof(T).IsAssignableFrom(t));
        if (type is null)
        {
            _logger.LogError("Failed to find shader type: {Name}", name);
            return default!;
        }

        var ctor = type.DeclaredConstructors?.FirstOrDefault();
        if (ctor is not null)
        {
            return (T)_shaders.GetOrAdd(name, (IWgslShader)ctor.Invoke(null));
        }

        _logger.LogError("Failed to find constructor in shader type: {Name}", name);
        return default!;
    }

    public ShaderReloadManager(IHostEnvironment environment, IConfiguration config, GpuContextHost gpuHost,
        ILogger<ShaderReloadManager> logger, IShaderReloadListener? listener = null)
    {
        _listener = listener;
        _gpuHost = gpuHost;
        _config = config.GetSection(nameof(ShaderReloadManager));
        _logger = logger;
        _watcherPath = Path.GetFullPath(Path.Combine(environment.ContentRootPath, _config["Path"] ?? "Shaders"));
        _watcher = new FileSystemWatcher(_watcherPath)
        {
            NotifyFilter = NotifyFilters.LastWrite,
            Filter = "*.wgsl.cs",
        };
        _shaderChannel = Channel.CreateUnbounded<(string, i64)>();
        _cancellationTokenSource = new CancellationTokenSource();
        _assemblyStream = new MemoryStream();
        _assemblyLoadContext = new AssemblyLoadContext(nameof(ShaderReloadManager), true);
        IndexCompiledImports();
    }

    private void IndexCompiledImports()
    {
        foreach (var shader in _compiled.Shaders)
        {
            if (string.IsNullOrEmpty(shader.ShaderSourceFile)) continue;
            var shaderPath = WatchPathOf(shader.ShaderSourceFile);
            UpdateShaderImports(shaderPath, shader.ShaderImportFiles);
        }
    }

    private string WatchPathOf(string path) => Path.Combine(_watcherPath, Path.GetFileName(path));

    private void UpdateShaderImports(string shaderPath, IReadOnlyList<string> importFiles)
    {
        if (_shaderImports.TryGetValue(shaderPath, out var oldImports))
        {
            foreach (var oldImport in oldImports)
            {
                if (_importDependents.TryGetValue(oldImport, out var dependents))
                {
                    dependents.Remove(shaderPath);
                    if (dependents.Count == 0) _importDependents.Remove(oldImport);
                }
            }
        }

        string[] nextImports = [.. importFiles.Select(WatchPathOf).Distinct(StringComparer.OrdinalIgnoreCase)];
        _shaderImports[shaderPath] = nextImports;
        foreach (var importPath in nextImports)
        {
            if (!_importDependents.TryGetValue(importPath, out var dependents))
            {
                dependents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _importDependents[importPath] = dependents;
            }

            dependents.Add(shaderPath);
        }
    }


    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        _logger.LogInformation("Shader file changed: {FullPath}", e.FullPath);
        _shaderChannel.Writer.TryWrite((e.FullPath, Stopwatch.GetTimestamp()));
    }


    private void OnError(object sender, ErrorEventArgs e)
    {
        _logger.LogError(e.GetException(), "Error in file watcher");
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _watcher.Changed += OnFileChanged;
        _watcher.Error += OnError;
        _watcher.EnableRaisingEvents = true;
        _logger.LogInformation("Watching Path {Path}", _watcherPath);

        _shaderTask = ShaderThread();
        return _shaderTask.IsCompleted ? _shaderTask : Task.CompletedTask;
    }

    [RequiresAssemblyFiles]
    private ShaderCompiler GetOrCreateCompiler()
    {
        if (_compiler is { } existing) return existing;

        var configurationSection = _config.GetRequiredSection("RequiredFiles");
        var supportTrees = configurationSection.GetChildren()
            .Select(file => CSharpSyntaxTree.ParseText(File.ReadAllText(file.Value!)))
            .ToArray();
        _compiler = new ShaderCompiler(supportTrees);
        _logger.LogInformation("Loaded {Count} syntax trees", supportTrees.Length);
        return _compiler;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _watcher.EnableRaisingEvents = false;
        _cancellationTokenSource.Cancel();
        return Task.CompletedTask;
    }

    /// <summary>
    /// The latest result per shader file, ordered by name: from hot reloads, including failed compilations, and from
    /// <see cref="ValidateShaderFilesAsync"/>.
    /// </summary>
    public IReadOnlyList<ShaderValidationResult> ShaderFileResults => _fileResultsSnapshot;

    private async Task ShaderThread()
    {
        var cancellationToken = _cancellationTokenSource.Token;

        // One save raises several change events; the source last handled tells the repeats apart.
        Dictionary<string, string> handled = new(StringComparer.OrdinalIgnoreCase);
        while (!_cancellationTokenSource.IsCancellationRequested)
        {
            if (!await _shaderChannel.Reader.WaitToReadAsync(cancellationToken)) continue;

            while (_shaderChannel.Reader.TryRead(out var change))
            {
                var (fullPath, changedAt) = change;
                try
                {
                    var source = await File.ReadAllTextAsync(fullPath, cancellationToken);
                    if (handled.GetValueOrDefault(fullPath) == source) continue;
                    handled[fullPath] = source;

                    if (IsImportOnlyFile(fullPath, source))
                    {
                        await ReloadImportDependentsAsync(fullPath, changedAt, cancellationToken);
                        continue;
                    }

                    var (shader, result) =
                        await CheckFileAsync(fullPath, source, _assemblyLoadContext, cancellationToken);
                    if (shader is not null && result.IsValid)
                    {
                        _shaders[shader.GetType().Name] = shader;
                        UpdateShaderImports(fullPath, shader.ShaderImportFiles);
                        _logger.LogInformation("Swapped in shader {Name}", result.ShaderName);
                        _listener?.OnShaderReloaded(CurrentShaders, changedAt);
                        continue;
                    }

                    _logger.LogError("Shader {Name} failed, keeping the current shader", result.ShaderName);
                    foreach (var line in result.Describe())
                    {
                        _logger.LogError("{ShaderMessage:l}", line);
                    }
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Failed to reload shader {FullPath}", fullPath);
                }
            }
        }
    }

    /// <summary>
    /// Compiles and validates the shader files in the watched folder the way hot reload does, without swapping any of
    /// them in, so the results reflect the files on disk rather than the shaders in use.
    /// </summary>
    /// <param name="force">Also recheck files whose source has not changed since their last result.</param>
    public async Task<IReadOnlyList<ShaderValidationResult>> ValidateShaderFilesAsync(bool force = false,
        CancellationToken cancellationToken = default)
    {
        var files = Directory.GetFiles(_watcherPath, "*.wgsl.cs");
        var shaderFiles = new List<string>();
        var context = new AssemblyLoadContext(nameof(ValidateShaderFilesAsync), isCollectible: true);
        try
        {
            foreach (var path in files)
            {
                var source = await File.ReadAllTextAsync(path, cancellationToken);
                if (IsImportOnlyFile(path, source)) continue;
                shaderFiles.Add(path);
                var cacheKey = await BuildSourceKeyAsync(path, source, cancellationToken);
                if (force || !_fileResults.TryGetValue(path, out var cached) || cached.Source != cacheKey)
                    await CheckFileAsync(path, source, context, cancellationToken, cacheKey);
            }
        }
        finally
        {
            context.Unload();
        }

        await _checkLock.WaitAsync(cancellationToken);
        try
        {
            foreach (var deleted in _fileResults.Keys.Except(shaderFiles, StringComparer.OrdinalIgnoreCase))
                _fileResults.TryRemove(deleted, out _);
            PublishResults();
        }
        finally
        {
            _checkLock.Release();
        }

        return ShaderFileResults;
    }

    private bool IsImportOnlyFile(string fullPath, string source) =>
        (_importDependents.ContainsKey(fullPath) || source.Contains("[GenerateWgsl", StringComparison.Ordinal)) &&
        !source.Contains("[GenerateShader", StringComparison.Ordinal);

    private async Task ReloadImportDependentsAsync(string importPath, i64 changedAt, CancellationToken cancellationToken)
    {
        if (!_importDependents.TryGetValue(importPath, out var dependents) || dependents.Count == 0)
        {
            _logger.LogInformation("WGSL import {ImportPath} changed, no compiled shaders depend on it", importPath);
            return;
        }

        var swappedAny = false;
        foreach (var shaderPath in dependents.ToArray())
        {
            if (!File.Exists(shaderPath)) continue;
            var shaderSource = await File.ReadAllTextAsync(shaderPath, cancellationToken);
            var (shader, result) =
                await CheckFileAsync(shaderPath, shaderSource, _assemblyLoadContext, cancellationToken);
            if (shader is not null && result.IsValid)
            {
                _shaders[shader.GetType().Name] = shader;
                UpdateShaderImports(shaderPath, shader.ShaderImportFiles);
                _logger.LogInformation("Swapped in shader {Name} after import {Import} changed", result.ShaderName,
                    Path.GetFileName(importPath));
                swappedAny = true;
            }
            else
            {
                _logger.LogError("Shader {Name} failed after import {Import} changed, keeping the current shader",
                    result.ShaderName, Path.GetFileName(importPath));
                foreach (var line in result.Describe())
                    _logger.LogError("{ShaderMessage:l}", line);
            }
        }

        if (swappedAny)
            _listener?.OnShaderReloaded(CurrentShaders, changedAt);
    }

    private async Task<string> BuildSourceKeyAsync(string shaderPath, string source, CancellationToken cancellationToken)
    {
        if (!_shaderImports.TryGetValue(shaderPath, out var imports) || imports.Length == 0)
            return source;

        var parts = new List<string>(imports.Length + 1) { source };
        foreach (var importPath in imports)
        {
            if (File.Exists(importPath))
                parts.Add(await File.ReadAllTextAsync(importPath, cancellationToken));
        }

        return string.Join("\0", parts);
    }

    private async Task<(IWgslShader? Shader, ShaderValidationResult Result)> CheckFileAsync(string fullPath,
        string source, AssemblyLoadContext context, CancellationToken cancellationToken, string? cacheKey = null)
    {
        var importedTrees = await ReadImportedTreesAsync(fullPath, cancellationToken);
        var key = cacheKey ?? await BuildSourceKeyAsync(fullPath, source, cancellationToken);
        await _checkLock.WaitAsync(cancellationToken);
        try
        {
            var (shader, errors) = CompileShader(fullPath, source, importedTrees, context);
            var result = shader is null
                ? ShaderValidationResult.CompileFailed(Path.GetFileName(fullPath).Replace(".wgsl.cs", ""), fullPath,
                    errors)
                : await new ShaderValidator(_gpuHost.Context.Device).ValidateAsync(shader, cancellationToken);
            _fileResults[fullPath] = (key, result);
            PublishResults();
            return (shader, result);
        }
        finally
        {
            _checkLock.Release();
        }
    }

    private async Task<SyntaxTree[]> ReadImportedTreesAsync(string shaderPath, CancellationToken cancellationToken)
    {
        if (!_shaderImports.TryGetValue(shaderPath, out var imports) || imports.Length == 0)
            return [];

        var trees = new List<SyntaxTree>(imports.Length);
        foreach (var importPath in imports)
        {
            if (File.Exists(importPath))
                trees.Add(CSharpSyntaxTree.ParseText(await File.ReadAllTextAsync(importPath, cancellationToken), path: importPath));
        }

        return [.. trees];
    }

    private void PublishResults() => _fileResultsSnapshot =
    [
        .. _fileResults.Values.Select(entry => entry.Result)
            .OrderBy(result => result.ShaderName, StringComparer.Ordinal)
    ];

    /// <returns>A new instance of the compiled shader, or null and the errors when compiling failed.</returns>
    [RequiresAssemblyFiles]
    private (IWgslShader? Shader, IReadOnlyList<ShaderMessage> Errors) CompileShader(string fullPath, string source,
        SyntaxTree[] importedTrees, AssemblyLoadContext context)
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