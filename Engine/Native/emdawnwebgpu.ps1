# Builds emdawnwebgpu (Dawn's webgpu.h over the browser's WebGPU API) for the browser host, from the Dawn checkout
# and desktop build tree that `dotnet run Engine/Native/build.cs -- dawn` leaves in AJIVA_NATIVE_ROOT.
#
#   pwsh Engine/Native/emdawnwebgpu.ps1
#
# Output in <AjivaNativeRoot>/emdawnwebgpu/browser-wasm/, picked up by Browser.csproj:
#   webgpu_dawn.a   webgpu.cpp compiled with the wasm workload's own emcc. The name makes the wasm SDK route
#                   WebGPUSharp's [DllImport("webgpu_dawn")] calls to it.
#   *.js            the JS libraries the link step needs, in link order.
#
# PROTOTYPE: a real version is a browser-wasm rid in Engine/Native/natives.json, built and packed by Engine/Native/build.cs into
# Ajiva.Native.Dawn (runtimes/browser-wasm/native plus a buildTransitive .targets for the --js-library flags), so
# the version hash covers the emcc version too.

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$browserProject = Join-Path $repo 'Engine/Client/Browser/Browser.csproj'

function Invoke-Checked([string] $exe, [string[]] $arguments) {
    & $exe @arguments
    if ($LASTEXITCODE -ne 0) { throw "$exe failed with exit code $LASTEXITCODE" }
}

# Use exactly the emscripten the wasm SDK links with: the static library must come from the same emcc.
$properties = (& dotnet msbuild $browserProject `
    -getProperty:EmscriptenSdkToolsPath -getProperty:EmscriptenNodeToolsPath `
    -getProperty:EmscriptenPythonToolsPath -getProperty:EmscriptenCacheSdkCacheDir `
    -getProperty:AjivaNativeRoot | ConvertFrom-Json).Properties
if ($LASTEXITCODE -ne 0) { throw 'Could not read the emscripten paths from Browser.csproj.' }
if (-not $properties.EmscriptenSdkToolsPath) {
    throw 'The wasm-tools workload for this SDK is missing. Run (elevated): dotnet workload install wasm-tools'
}

$sdk = [IO.Path]::GetFullPath($properties.EmscriptenSdkToolsPath)
$python = Join-Path ([IO.Path]::GetFullPath($properties.EmscriptenPythonToolsPath)) 'python.exe'
$emscripten = Join-Path $sdk 'emscripten'
$env:DOTNET_EMSCRIPTEN_LLVM_ROOT = Join-Path $sdk 'bin'
$env:DOTNET_EMSCRIPTEN_BINARYEN_ROOT = $sdk
$env:DOTNET_EMSCRIPTEN_NODE_JS = Join-Path ([IO.Path]::GetFullPath($properties.EmscriptenNodeToolsPath)) 'bin/node.exe'
$env:EM_CACHE = $properties.EmscriptenCacheSdkCacheDir
$env:EM_FROZEN_CACHE = '1'

$nativeRoot = $properties.AjivaNativeRoot
$dawnSource = Join-Path $nativeRoot 'dawn/src'
$dawnBuild = Join-Path $nativeRoot 'dawn/build/win-x64/release'
if (-not (Test-Path (Join-Path $dawnBuild 'build.ninja'))) {
    throw "No Dawn build tree at $dawnBuild. Run: dotnet run Engine/Native/build.cs -- dawn"
}

# Dawn's generator writes the emdawnwebgpu webgpu.h and JS tables from dawn.json; it needs no emscripten.
Invoke-Checked cmake @('--build', $dawnBuild, '--target', 'emdawnwebgpu_headers_gen', 'emdawnwebgpu_js_gen')
$generated = Join-Path $dawnBuild 'gen/src/emdawnwebgpu'
$include = Join-Path $generated 'include'
$bindings = Join-Path $dawnSource 'third_party/emdawnwebgpu/pkg/webgpu/src'
$snippets = Join-Path $dawnSource 'src/emdawnwebgpu/snippets'

$out = Join-Path $nativeRoot 'emdawnwebgpu/browser-wasm'
$work = Join-Path $nativeRoot 'emdawnwebgpu/obj'
New-Item -ItemType Directory -Force $out, $work | Out-Null

# Struct offsets for library_webgpu.js, measured by compiling against the generated webgpu.h.
$structInfo32 = Join-Path $work 'webgpu_generated_struct_info32.json'
Invoke-Checked $python @((Join-Path $emscripten 'tools/gen_struct_info.py'), '-q',
    (Join-Path $generated 'struct_info_webgpu.json'), "-I=$include", "-o=$structInfo32")

# The JS library carries a wasm32 and a wasm64 table and picks one by MEMORY64. .NET wasm is wasm32 only, and the
# workload's frozen cache has no wasm64 sysroot to measure with, so the wasm32 table fills both slots.
$structInfoJs = Join-Path $out 'library_webgpu_generated_struct_info.js'
$parts = @(
    (Join-Path $snippets 'library_webgpu_struct_info_part1.txt'), $structInfo32,
    (Join-Path $snippets 'library_webgpu_struct_info_part2.txt'), $structInfo32,
    (Join-Path $snippets 'library_webgpu_struct_info_part3.txt'))
Set-Content -NoNewline -Path $structInfoJs -Value (($parts | ForEach-Object { Get-Content -Raw $_ }) -join '')

# Same flags as emdawnwebgpu.port.py for an optimized build without shared memory (.NET wasm is single-threaded).
$object = Join-Path $work 'webgpu.o'
Invoke-Checked $python @((Join-Path $emscripten 'em++.py'), '-std=c++20', '-fno-exceptions', '-Wall', '-Werror',
    '-O2', '-DNDEBUG', '-g', '-isystem', $include, '-c', (Join-Path $bindings 'webgpu.cpp'), '-o', $object)
$stubs = Join-Path $work 'stubs.o'
Invoke-Checked $python @((Join-Path $emscripten 'emcc.py'), '-Wall', '-Werror', '-O2', '-DNDEBUG',
    '-isystem', $include, '-c', (Join-Path $PSScriptRoot 'emdawnwebgpu-stubs.c'), '-o', $stubs)
$archive = Join-Path $out 'webgpu_dawn.a'
Remove-Item -ErrorAction SilentlyContinue $archive
Invoke-Checked $python @((Join-Path $emscripten 'emar.py'), 'rcs', $archive, $object, $stubs)

Copy-Item -Force (Join-Path $generated 'library_webgpu_enum_tables.js'), (Join-Path $generated 'library_webgpu_generated_sig_info.js'), (Join-Path $bindings 'library_webgpu.js'), (Join-Path $bindings 'webgpu-externs.js') $out

Write-Host "emdawnwebgpu built into $out"
