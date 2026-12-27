// Builds the native libraries the client loads from pinned sources. Recipes are in natives.json next to this file.
//
//   dotnet run Engine/Native/build.cs -- [lib ...] [--config <name>] [--rid <rid>] [--jobs <n>] [--msbuild-only]
//
// Each recipe names one config that is packed as a NuGet package with runtimes/<rid>/native assets into the repo's
// local feed (Engine/Native/.feed). Other configs (debug) are only built; projects use them straight from the build
// directory through the AjivaNative<Lib> MSBuild property, see the generated Natives.targets.
//
// Sources and build trees live in AJIVA_NATIVE_ROOT (default: ajiva-native next to the repo checkout), outside the
// repo, so `dotnet clean` and IDE indexing never touch them.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

try
{
    var options = CliOptions.Parse(args);
    var paths = NativePaths.Locate();
    var recipes = Recipe.LoadAll(paths.RecipeFile, paths.PackProject);

    var unknown = options.Libs.Where(lib => !recipes.ContainsKey(lib)).ToArray();
    if (unknown.Length > 0)
        throw new NativeBuildException(
            $"Unknown lib(s): {string.Join(", ", unknown)}. Known: {string.Join(", ", recipes.Keys)}.");

    NativeMsBuildFiles.Write(paths, recipes.Values);
    if (options.MsBuildOnly) return 0;

    var toolchain = Toolchain.Prepare(options.Rid);
    var selected = options.Libs.Count > 0 ? options.Libs.Select(lib => recipes[lib]) : recipes.Values;
    foreach (var recipe in selected)
        new NativeBuild(recipe, options.Config ?? recipe.PackageConfig, options, paths, toolchain).Run();
    return 0;
}
catch (NativeBuildException e)
{
    Console.Error.WriteLine($"native build failed: {e.Message}");
    return 1;
}

sealed record CliOptions(IReadOnlyList<string> Libs, string? Config, string Rid, int Jobs, bool MsBuildOnly)
{
    public static CliOptions Parse(string[] args)
    {
        List<string> libs = [];
        string? config = null;
        var rid = RuntimeInformation.RuntimeIdentifier;
        var jobs = Environment.ProcessorCount;
        var msBuildOnly = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--config": config = Value(args, ref i); break;
                case "--rid": rid = Value(args, ref i); break;
                case "--jobs": jobs = int.Parse(Value(args, ref i)); break;
                case "--msbuild-only": msBuildOnly = true; break;
                case var flag when flag.StartsWith("--"): throw new NativeBuildException($"Unknown option {flag}.");
                default: libs.Add(args[i]); break;
            }
        }

        return new CliOptions(libs, config, rid, jobs, msBuildOnly);

        static string Value(string[] args, ref int i) =>
            ++i < args.Length ? args[i] : throw new NativeBuildException($"{args[i - 1]} needs a value.");
    }
}

sealed record NativePaths(string Folder, string NativeRoot)
{
    public string RecipeFile => Path.Combine(Folder, "natives.json");
    public string NativesProps => Path.Combine(Folder, "Natives.props");
    public string NativesTargets => Path.Combine(Folder, "Natives.targets");
    public string PackProject => Path.Combine(Folder, "package", "Ajiva.Native.Package.csproj");
    public string Feed => Path.Combine(Folder, ".feed");
    public string LibRoot(string lib) => Path.Combine(NativeRoot, lib);

    public static NativePaths Locate([CallerFilePath] string thisFile = "")
    {
        var folder = Path.GetDirectoryName(thisFile)!;
        var nativeRoot = Environment.GetEnvironmentVariable("AJIVA_NATIVE_ROOT") is { Length: > 0 } configured
            ? Path.GetFullPath(configured)
            : Path.GetFullPath(Path.Combine(folder, "..", "..", "..", "ajiva-native"));
        return new NativePaths(folder, nativeRoot);
    }
}

/// <param name="Outputs">Files the build must produce, relative to the build directory.</param>
/// <param name="Symbols">Debug symbols, taken along when the config produces them.</param>
sealed record RidRecipe(IReadOnlyList<string> Flags, IReadOnlyList<string> Outputs, IReadOnlyList<string> Symbols);

/// <param name="Git">Where the upstream sources come from, or null if everything is in the sidecar.</param>
/// <param name="Rev">The commit of <paramref name="Git"/>.</param>
sealed record Recipe(
    string Name,
    string Package,
    string UpstreamVersion,
    string Description,
    string? Git,
    string? Rev,
    string? FetchDependenciesFlag,
    string? Target,
    string? Sidecar,
    IReadOnlyList<string> Flags,
    string PackageConfig,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Configs,
    IReadOnlyDictionary<string, RidRecipe> Rids,
    IReadOnlyDictionary<string, string> ConfigHashes,
    string PackageHash)
{
    /// <summary>
    /// Derived from the packaged config's recipe and the packaging project, so any change to sources, flags or
    /// package layout produces a new version. NuGet never re-extracts a version it already has in its global cache,
    /// so reusing a version would serve a stale package.
    /// </summary>
    public string PackageVersion => Rev is null
        ? $"{UpstreamVersion}-r{PackageHash}"
        : $"{UpstreamVersion}-g{Rev[..7]}.r{PackageHash}";

    /// <summary>The MSBuild property that switches projects to a local build, for example <c>AjivaNativeDawn</c>.</summary>
    public string OverrideProperty => $"AjivaNative{char.ToUpperInvariant(Name[0])}{Name[1..]}";

    public RidRecipe ForRid(string rid) => Rids.TryGetValue(rid, out var recipe)
        ? recipe
        : throw new NativeBuildException($"{Name} has no recipe for {rid}. Known: {string.Join(", ", Rids.Keys)}.");

    public IReadOnlyList<string> ConfigFlags(string config) => Configs.TryGetValue(config, out var flags)
        ? flags
        : throw new NativeBuildException($"{Name} has no config {config}. Known: {string.Join(", ", Configs.Keys)}.");

    public static IReadOnlyDictionary<string, Recipe> LoadAll(string file, string packProject)
    {
        // Line endings are normalised so checkouts with different autocrlf settings agree on the version.
        var packaging = File.ReadAllText(packProject).ReplaceLineEndings("\n");
        var root = JsonNode.Parse(File.ReadAllText(file)) ?? throw new NativeBuildException($"{file} is empty.");
        var libs = root["libs"]?.AsObject() ?? throw new NativeBuildException($"{file} has no \"libs\" object.");
        return libs.ToDictionary(lib => lib.Key,
            lib => Parse(lib.Key, lib.Value!.AsObject(), packaging, Path.GetDirectoryName(file)!));
    }

    static Recipe Parse(string name, JsonObject json, string packaging, string recipeDirectory)
    {
        string Required(string key) => json[key]?.GetValue<string>()
            ?? throw new NativeBuildException($"Recipe {name} is missing \"{key}\".");

        var rids = (json["rids"]?.AsObject() ?? throw new NativeBuildException($"Recipe {name} has no \"rids\"."))
            .ToDictionary(rid => rid.Key, rid => new RidRecipe(
                Strings(rid.Value!["flags"]),
                Strings(rid.Value!["outputs"]) is { Count: > 0 } outputs
                    ? outputs
                    : throw new NativeBuildException($"Recipe {name}/{rid.Key} lists no outputs."),
                Strings(rid.Value!["symbols"])));

        var configs = (json["configs"]?.AsObject()
                ?? throw new NativeBuildException($"Recipe {name} has no \"configs\"."))
            .ToDictionary(config => config.Key, config => Strings(config.Value!["flags"]));
        var packageConfig = Required("packageConfig");
        if (!configs.ContainsKey(packageConfig))
            throw new NativeBuildException($"Recipe {name} packages config {packageConfig}, which it does not define.");

        var git = json["git"]?.GetValue<string>();
        var rev = git is null ? null : Required("rev");
        if (rev is { Length: not 40 }) throw new NativeBuildException($"Recipe {name} must pin a full 40-character commit.");

        // Each config hashes the recipe with only its own config in it, so tuning the debug flags leaves the
        // release package version and build directory alone.
        var canonical = configs.Keys.ToDictionary(config => config, config => CanonicalFor(json, config));
        var sidecar = json["sidecar"]?.GetValue<string>();
        if (json["target"] is null && sidecar is null)
            throw new NativeBuildException($"Recipe {name} needs a \"target\", a \"sidecar\" or both.");
        if (git is null && json["target"] is not null)
            throw new NativeBuildException($"Recipe {name} has a \"target\", but no \"git\" it could come from.");
        var sidecarSources = sidecar is null ? "" : string.Concat(
            Directory.EnumerateFiles(Path.Combine(recipeDirectory, sidecar), "*", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal)
                .Select(file => Path.GetRelativePath(recipeDirectory, file).Replace('\\', '/') + "\n"
                    + File.ReadAllText(file).ReplaceLineEndings("\n") + "\n"));
        return new Recipe(name, Required("package"), Required("upstreamVersion"), Required("description"),
            git, rev, json["fetchDependenciesFlag"]?.GetValue<string>(), json["target"]?.GetValue<string>(),
            sidecar,
            Strings(json["flags"]), packageConfig, configs, rids,
            canonical.ToDictionary(c => c.Key, c => ShortHash(c.Value)),
            ShortHash(canonical[packageConfig] + "\n" + packaging + "\n" + sidecarSources));
    }

    static string CanonicalFor(JsonObject json, string config)
    {
        var copy = json.DeepClone().AsObject();
        copy["configs"] = new JsonObject { [config] = json["configs"]![config]!.DeepClone() };
        return copy.ToJsonString();
    }

    static string ShortHash(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)))[..7];

    static IReadOnlyList<string> Strings(JsonNode? node) =>
        node?.AsArray().Select(item => item!.GetValue<string>()).ToArray() ?? [];
}

/// <summary>
/// Writes Natives.props (package versions, imported by Directory.Packages.props) and Natives.targets (local build
/// overrides, imported by Directory.Build.targets). Both follow from natives.json alone, so they are identical on
/// every machine and committed. Files are only touched when their content changes.
/// </summary>
static class NativeMsBuildFiles
{
    const string Header = "  <!-- Generated by Engine/Native/build.cs from Engine/Native/natives.json. Do not edit. -->";

    public static void Write(NativePaths paths, IEnumerable<Recipe> recipes)
    {
        var ordered = recipes.OrderBy(r => r.Name, StringComparer.Ordinal).ToArray();
        WriteIfChanged(paths.NativesProps, Props(ordered));
        WriteIfChanged(paths.NativesTargets, Targets(ordered));
    }

    static string Props(IEnumerable<Recipe> recipes)
    {
        var xml = new StringBuilder()
            .AppendLine("<Project>")
            .AppendLine(Header)
            .AppendLine("  <PropertyGroup>")
            .AppendLine("    <AjivaNativeRoot Condition=\"'$(AjivaNativeRoot)' == ''\">$(AJIVA_NATIVE_ROOT)</AjivaNativeRoot>")
            .AppendLine("    <AjivaNativeRoot Condition=\"'$(AjivaNativeRoot)' == ''\">$(MSBuildThisFileDirectory)../../../ajiva-native</AjivaNativeRoot>")
            .AppendLine("    <AjivaNativeRoot>$([MSBuild]::NormalizeDirectory('$(AjivaNativeRoot)'))</AjivaNativeRoot>")
            .AppendLine("  </PropertyGroup>")
            .AppendLine("  <ItemGroup>");
        foreach (var recipe in recipes)
            xml.AppendLine($"    <PackageVersion Include=\"{recipe.Package}\" Version=\"{recipe.PackageVersion}\" />");
        return xml.AppendLine("  </ItemGroup>").AppendLine("</Project>").ToString();
    }

    static string Targets(IEnumerable<Recipe> recipes)
    {
        var xml = new StringBuilder()
            .AppendLine("<Project>")
            .AppendLine(Header)
            .AppendLine("  <PropertyGroup>")
            .AppendLine("    <_AjivaNativeRid>$(RuntimeIdentifier)</_AjivaNativeRid>")
            .AppendLine("    <_AjivaNativeRid Condition=\"'$(_AjivaNativeRid)' == ''\">$(NETCoreSdkRuntimeIdentifier)</_AjivaNativeRid>")
            .AppendLine("  </PropertyGroup>");

        foreach (var recipe in recipes)
        {
            var property = recipe.OverrideProperty;
            var dir = $"_{property}Dir";
            var files = $"_{property}File";
            var configs = string.Join(", ", recipe.Configs.Keys);
            xml.AppendLine()
                .AppendLine($"  <!-- {recipe.Name}: {property} empty or 'package' uses {recipe.Package}; a config name ({configs})")
                .AppendLine($"       uses that local build from $(AjivaNativeRoot); any other value is a directory with the built files. -->")
                .AppendLine($"  <PropertyGroup Condition=\"'$({property})' != '' And '$({property})' != 'package'\">")
                .AppendLine($"    <{dir} Condition=\"$([System.IO.Path]::IsPathRooted('$({property})'))\">$([MSBuild]::NormalizeDirectory('$({property})'))</{dir}>")
                .AppendLine($"    <{dir} Condition=\"'$({dir})' == ''\">$([MSBuild]::NormalizeDirectory('$(AjivaNativeRoot)', '{recipe.Name}', 'build', '$(_AjivaNativeRid)', '$({property})'))</{dir}>")
                .AppendLine("  </PropertyGroup>")
                .AppendLine($"  <ItemGroup Condition=\"'$({dir})' != ''\">")
                .AppendLine($"    <PackageReference Update=\"{recipe.Package}\" ExcludeAssets=\"native\" />")
                .AppendLine("  </ItemGroup>");

            foreach (var (rid, ridRecipe) in recipe.Rids.OrderBy(r => r.Key, StringComparer.Ordinal))
            {
                xml.AppendLine($"  <ItemGroup Condition=\"'$({dir})' != '' And '$(_AjivaNativeRid)' == '{rid}'\">");
                foreach (var output in ridRecipe.Outputs)
                    xml.AppendLine($"    <{files} Include=\"$({dir}){output}\" Required=\"true\" />");
                foreach (var symbol in ridRecipe.Symbols)
                    xml.AppendLine($"    <{files} Include=\"$({dir}){symbol}\" Required=\"false\" />");
                xml.AppendLine("  </ItemGroup>");
            }

            // The files land in the output root, which the package never uses (it ships under runtimes/), so a stale
            // local copy is removed by IncrementalClean once the override is switched off. Watch makes `dotnet watch`
            // restart the app after a native rebuild.
            xml.AppendLine($"  <ItemGroup Condition=\"'$({dir})' != ''\">")
                .AppendLine($"    <Watch Include=\"@({files})\" />")
                .AppendLine("  </ItemGroup>")
                .AppendLine($"  <Target Name=\"_Use{property}LocalBuild\" BeforeTargets=\"AssignTargetPaths\"")
                .AppendLine($"          Condition=\"'$({dir})' != '' And '@(PackageReference->WithMetadataValue('Identity', '{recipe.Package}'))' != ''\">")
                .AppendLine($"    <Error Condition=\"'%({files}.Required)' == 'true' And !Exists('%({files}.FullPath)')\"")
                .AppendLine($"           Text=\"{property}=$({property}) needs %({files}.FullPath). Build it with: dotnet run Engine/Native/build.cs -- {recipe.Name} --config &lt;config&gt;\" />")
                .AppendLine("    <ItemGroup>")
                .AppendLine($"      <None Include=\"@({files})\" Condition=\"Exists('%(FullPath)')\" Link=\"%(Filename)%(Extension)\"")
                .AppendLine("            CopyToOutputDirectory=\"PreserveNewest\" Visible=\"false\" />")
                .AppendLine("    </ItemGroup>")
                .AppendLine($"    <Message Importance=\"high\" Text=\"$(MSBuildProjectName): using local {recipe.Name} from $({dir})\" />")
                .AppendLine("  </Target>");
        }

        return xml.AppendLine("</Project>").ToString();
    }

    static void WriteIfChanged(string file, string content)
    {
        if (File.Exists(file) && File.ReadAllText(file) == content) return;
        File.WriteAllText(file, content);
        Console.WriteLine($"Updated {file}");
    }
}

/// <summary>The environment every native tool runs in, with the MSVC developer environment loaded on Windows.</summary>
sealed class Toolchain(Dictionary<string, string> environment)
{
    public IReadOnlyDictionary<string, string> Environment => environment;

    public static Toolchain Prepare(string rid)
    {
        var environment = System.Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string)e.Value!, StringComparer.OrdinalIgnoreCase);

        if (OperatingSystem.IsWindows())
        {
            if (Which("cl", environment) is null)
                LoadVisualStudioEnvironment(rid, environment);

            // Git's default Schannel backend fails here when the certificate revocation server is unreachable. Dawn's
            // dependency fetch spawns its own git processes, so this is set through the environment, not `git -c`.
            environment["GIT_CONFIG_COUNT"] = "1";
            environment["GIT_CONFIG_KEY_0"] = "http.sslBackend";
            environment["GIT_CONFIG_VALUE_0"] = "openssl";
        }

        string[] required = OperatingSystem.IsWindows()
            ? ["git", "cmake", "ninja", "python", "cl", "dotnet"]
            : ["git", "cmake", "ninja", "python3", "dotnet"];
        var missing = required.Where(tool => Which(tool, environment) is null).ToArray();
        if (missing.Length > 0)
            throw new NativeBuildException($"Missing tools on PATH: {string.Join(", ", missing)}.");

        return new Toolchain(environment);
    }

    public string Describe()
    {
        var cmake = Tool.Capture("cmake", ["--version"], null, this).Split('\n')[0].Trim();
        var ninja = Tool.Capture("ninja", ["--version"], null, this).Trim();
        var parts = new List<string> { cmake, $"ninja {ninja}" };
        if (environment.TryGetValue("VCToolsVersion", out var msvc)) parts.Add($"MSVC {msvc.Trim()}");
        if (environment.TryGetValue("WindowsSDKVersion", out var sdk)) parts.Add($"Windows SDK {sdk.Trim('\\', ' ')}");
        return string.Join("; ", parts);
    }

    static void LoadVisualStudioEnvironment(string rid, Dictionary<string, string> environment)
    {
        var vswhere = Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFilesX86),
            "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!File.Exists(vswhere))
            throw new NativeBuildException("MSVC is not on PATH and vswhere.exe was not found. Install Visual Studio "
                + "with the C++ workload or run from a Developer PowerShell.");

        var installation = Tool.Capture(vswhere,
            ["-latest", "-products", "*", "-requires", "Microsoft.VisualStudio.Component.VC.Tools.x86.x64",
                "-property", "installationPath"], null, null).Trim();
        var devCmd = Path.Combine(installation, "Common7", "Tools", "VsDevCmd.bat");
        if (installation.Length == 0 || !File.Exists(devCmd))
            throw new NativeBuildException("No Visual Studio installation with the C++ x64 tools was found.");

        var targetArch = rid.EndsWith("-arm64", StringComparison.Ordinal) ? "arm64" : "x64";
        var hostArch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        Console.WriteLine($"Loading MSVC environment from {devCmd} ({hostArch} -> {targetArch})");

        // cmd.exe needs the whole command as one string; ArgumentList would quote it in a way cmd /s /c rejects.
        var start = new ProcessStartInfo("cmd.exe")
        {
            Arguments = $"/s /c \"\"{devCmd}\" -arch={targetArch} -host_arch={hostArch} -no_logo && set\"",
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        // VsDevCmd.bat calls vswhere itself and expects to find it on PATH.
        start.Environment["PATH"] = $"{Path.GetDirectoryName(vswhere)};{environment.GetValueOrDefault("PATH")}";
        using var process = Process.Start(start)
            ?? throw new NativeBuildException("Could not start cmd.exe.");
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new NativeBuildException($"VsDevCmd.bat failed with exit code {process.ExitCode}.");

        foreach (var line in output.Split('\n'))
        {
            var separator = line.IndexOf('=');
            if (separator > 0) environment[line[..separator]] = line[(separator + 1)..].TrimEnd('\r');
        }
    }

    public static string? Which(string tool, IReadOnlyDictionary<string, string> environment)
    {
        if (Path.IsPathRooted(tool)) return File.Exists(tool) ? tool : null;
        var extensions = OperatingSystem.IsWindows()
            ? (environment.GetValueOrDefault("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';')
            : [""];
        foreach (var directory in (environment.GetValueOrDefault("PATH") ?? "").Split(Path.PathSeparator))
        foreach (var extension in extensions)
        {
            if (directory.Length == 0) continue;
            var candidate = Path.Combine(directory, tool + extension);
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }
}

sealed class NativeBuild(Recipe recipe, string config, CliOptions options, NativePaths paths, Toolchain toolchain)
{
    readonly RidRecipe _rid = recipe.ForRid(options.Rid);
    readonly IReadOnlyList<string> _flags = [.. recipe.Flags, .. recipe.ConfigFlags(config), .. recipe.ForRid(options.Rid).Flags];
    bool Packaged => config == recipe.PackageConfig;
    string LibRoot => paths.LibRoot(recipe.Name);
    string Source => Path.Combine(LibRoot, "src");
    string Build => Path.Combine(LibRoot, "build", options.Rid, config);
    string Stage => Path.Combine(LibRoot, "stage", recipe.PackageVersion);
    string DependenciesMarker => Path.Combine(LibRoot, $"dependencies-{recipe.Rev?[..12]}.fetched");
    string ConfigureStamp => Path.Combine(Build, "ajiva-recipe.stamp");

    public void Run()
    {
        Console.WriteLine(Packaged
            ? $"== {recipe.Name} {config} -> {recipe.Package} {recipe.PackageVersion} ({options.Rid})"
            : $"== {recipe.Name} {config} ({options.Rid}), local build only");
        Fetch();
        Configure();
        Compile();
        CompileSidecar();
        if (!Packaged)
        {
            Console.WriteLine($"Built {Build}");
            Console.WriteLine($"Use it with <{recipe.OverrideProperty}>{config}</{recipe.OverrideProperty}> in "
                + $"Engine/Native/Natives.local.props, or -p:{recipe.OverrideProperty}={config}.");
            return;
        }

        var files = StageOutputs();
        Pack(files);
    }

    void Fetch()
    {
        if (recipe is not { Git: { } git, Rev: { } rev }) return;
        if (Directory.Exists(Path.Combine(Source, ".git"))
            && Tool.TryCapture("git", ["-C", Source, "rev-parse", "HEAD"], toolchain)?.Trim() == rev)
            return;

        Console.WriteLine($"Fetching {git} at {rev}");
        Directory.CreateDirectory(Source);
        if (!Directory.Exists(Path.Combine(Source, ".git")))
            Tool.Run("git", ["init", "--quiet", Source], null, toolchain);
        Tool.Run("git", ["-C", Source, "fetch", "--depth", "1", git, rev], null, toolchain);
        Tool.Run("git", ["-C", Source, "checkout", "--quiet", "--detach", "FETCH_HEAD"], null, toolchain);

        var head = Tool.Capture("git", ["-C", Source, "rev-parse", "HEAD"], null, toolchain).Trim();
        if (head != rev) throw new NativeBuildException($"Checked out {head}, expected {rev}.");
    }

    void Configure()
    {
        if (recipe.Target is null) return;
        var stamp = $"{recipe.ConfigHashes[config]} {options.Rid}";
        var dependenciesFetched = recipe.FetchDependenciesFlag is null || File.Exists(DependenciesMarker);
        if (dependenciesFetched && File.Exists(Path.Combine(Build, "build.ninja"))
            && File.Exists(ConfigureStamp) && File.ReadAllText(ConfigureStamp) == stamp)
            return;

        List<string> arguments = ["-S", Source, "-B", Build, "-G", "Ninja"];
        arguments.AddRange(_flags.Select(flag => $"-D{flag}"));
        if (recipe.FetchDependenciesFlag is { } fetchFlag)
            arguments.Add($"-D{fetchFlag}={(dependenciesFetched ? "OFF" : "ON")}");

        Tool.Run("cmake", arguments, null, toolchain);
        if (!dependenciesFetched) File.WriteAllText(DependenciesMarker, recipe.Rev);
        File.WriteAllText(ConfigureStamp, stamp);
    }

    void Compile()
    {
        if (recipe.Target is not { } target) return;
        Tool.Run("cmake", ["--build", Build, "--target", target, "--parallel", options.Jobs.ToString()],
            null, toolchain);
    }

    void CompileSidecar()
    {
        if (recipe.Sidecar is not { } sidecar) return;
        // The sidecar gets the pinned checkout as <NAME>_SOURCE_DIR and writes its outputs to <NAME>_BUILD_DIR.
        var prefix = recipe.Name.ToUpperInvariant().Replace('-', '_');
        var build = Path.Combine(Build, "ajiva-sidecar");
        // --fresh: CMake refuses a build folder that another checkout configured.
        Tool.Run("cmake", ["--fresh", "-S", Path.Combine(paths.Folder, sidecar), "-B", build, "-G", "Ninja",
            .. recipe.Git is null ? Array.Empty<string>() : [$"-D{prefix}_SOURCE_DIR={Source}"], $"-D{prefix}_BUILD_DIR={Build}",
            .. _flags.Where(flag => flag.StartsWith("CMAKE_", StringComparison.Ordinal)).Select(flag => $"-D{flag}")],
            null, toolchain);
        Tool.Run("cmake", ["--build", build, "--parallel", options.Jobs.ToString()], null, toolchain);
    }

    IReadOnlyList<StagedFile> StageOutputs()
    {
        var nativeDir = Path.Combine(Stage, "runtimes", options.Rid, "native");
        Directory.CreateDirectory(nativeDir);
        List<StagedFile> files = [];
        var symbols = _rid.Symbols.Where(symbol => File.Exists(Path.Combine(Build, symbol)));
        foreach (var output in _rid.Outputs.Concat(symbols))
        {
            var built = Path.Combine(Build, output);
            if (!File.Exists(built)) throw new NativeBuildException($"Build did not produce {built}.");
            var staged = Path.Combine(nativeDir, Path.GetFileName(output));
            File.Copy(built, staged, overwrite: true);
            using var stream = File.OpenRead(staged);
            files.Add(new StagedFile($"runtimes/{options.Rid}/native/{Path.GetFileName(output)}",
                Convert.ToHexStringLower(SHA256.HashData(stream)), stream.Length));
        }

        WriteBuildRecord(files);
        return files;
    }

    /// <summary>
    /// Records what went into this rid's binaries. The record ships inside the package, so a binary can always be
    /// traced back to its source and flags without a committed lock file (MSVC output is not bit-reproducible).
    /// </summary>
    void WriteBuildRecord(IReadOnlyList<StagedFile> files)
    {
        var recordFile = Path.Combine(Stage, "ajiva-native.json");
        var record = File.Exists(recordFile)
            ? JsonNode.Parse(File.ReadAllText(recordFile))!.AsObject()
            : new JsonObject
            {
                ["package"] = recipe.Package,
                ["version"] = recipe.PackageVersion,
                ["git"] = recipe.Git,
                ["rev"] = recipe.Rev,
                ["config"] = config,
                ["builds"] = new JsonObject(),
            };

        record["builds"]![options.Rid] = new JsonObject
        {
            ["flags"] = new JsonArray([.. _flags.Select(f => JsonValue.Create(f))]),
            ["toolchain"] = toolchain.Describe(),
            ["builtAt"] = DateTimeOffset.UtcNow.ToString("O"),
            ["files"] = new JsonArray([
                .. files.Select(f => new JsonObject
                {
                    ["path"] = f.PackagePath, ["sha256"] = f.Sha256, ["size"] = f.Size,
                }),
            ]),
        };

        using var stream = File.Create(recordFile);
        using var writer = new Utf8JsonWriter(stream,
            new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        record.WriteTo(writer);
    }

    void Pack(IReadOnlyList<StagedFile> files)
    {
        Directory.CreateDirectory(paths.Feed);
        var packRoot = Path.Combine(LibRoot, "pack");
        Tool.Run("dotnet",
        [
            "pack", paths.PackProject, "--nologo", "--output", paths.Feed,
            $"-p:NativePackageId={recipe.Package}",
            $"-p:NativePackageVersion={recipe.PackageVersion}",
            // MSBuild splits -p values on ',' and ';'; %2C and %3B are its escapes for them.
            $"-p:NativeDescription={recipe.Description.Replace(",", "%2C").Replace(";", "%3B")}",
            $"-p:NativeStageDir={Stage}{Path.DirectorySeparatorChar}",
            $"-p:BaseIntermediateOutputPath={Path.Combine(packRoot, "obj")}{Path.DirectorySeparatorChar}",
            $"-p:BaseOutputPath={Path.Combine(packRoot, "bin")}{Path.DirectorySeparatorChar}",
        ], null, toolchain);

        Console.WriteLine($"Packed {recipe.Package} {recipe.PackageVersion} into {paths.Feed}");
        foreach (var file in files) Console.WriteLine($"  {file.PackagePath}  {file.Size,12:N0} B  sha256 {file.Sha256}");
    }

    sealed record StagedFile(string PackagePath, string Sha256, long Size);
}

static class Tool
{
    public static void Run(string tool, IEnumerable<string> arguments, string? workingDirectory, Toolchain toolchain)
    {
        using var process = Start(tool, arguments, workingDirectory, toolchain.Environment, redirect: false);
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new NativeBuildException($"{tool} exited with code {process.ExitCode}.");
    }

    public static string Capture(string tool, IEnumerable<string> arguments, string? workingDirectory,
        Toolchain? toolchain)
    {
        using var process = Start(tool, arguments, workingDirectory, toolchain?.Environment, redirect: true);
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new NativeBuildException($"{tool} exited with code {process.ExitCode}.");
        return output;
    }

    public static string? TryCapture(string tool, IEnumerable<string> arguments, Toolchain toolchain)
    {
        using var process = Start(tool, arguments, null, toolchain.Environment, redirect: true);
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output : null;
    }

    static Process Start(string tool, IEnumerable<string> arguments, string? workingDirectory,
        IReadOnlyDictionary<string, string>? environment, bool redirect)
    {
        var executable = environment is null ? tool : Toolchain.Which(tool, environment) ?? tool;
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect,
            WorkingDirectory = workingDirectory ?? "",
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (environment is not null)
        {
            start.Environment.Clear();
            foreach (var (key, value) in environment) start.Environment[key] = value;
        }

        var process = Process.Start(start)
            ?? throw new NativeBuildException($"Could not start {tool}.");
        if (redirect) process.ErrorDataReceived += (_, e) => { if (e.Data is { } line) Console.Error.WriteLine(line); };
        if (redirect) process.BeginErrorReadLine();
        return process;
    }
}

sealed class NativeBuildException(string message) : Exception(message);
