# WGSL Generator

A Roslyn source generator that translates C# shader classes marked `[GenerateShader]` to WGSL and generates the
binding helpers that follow from the shader. Shaders live in `Engine/Client/Renderer/Wgsl/*.wgsl.cs`; the C# types and
intrinsics they use come from `BuiltIn.cs`.

For each shader class it generates:

- `ShaderSource`, the WGSL text, and `VertexEntryPoint` / `FragmentEntryPoint` / `ComputeEntryPoint`;
- `CreateBindGroupLayoutN` and `CreateBindGroupN` per `[Group(N)]`, from the bindings' types and `[BindingMode]`;
- `GetVertexBufferLayout(...)` for vertex shader inputs, one step mode per input struct;
- `CreatePipelineLayout` and `CreateShaderModule`;
- `ColorTarget(...)` to build the targets array in fragment output order.

Pipeline state (blending, depth, topology, culling) is not derived from the shader, so the caller still builds the
render or compute pipeline.

## Output library

The MSBuild property `WgslGeneratorApi` chooses what the helpers are written against. `WebGpuSharp` (the default) is
the only value so far; anything else is reported as WGSL020. `Directory.Build.props` makes the property visible to the
generator.

## Packed vertex inputs

Vertex inputs are read as 32-bit types by default (`vec4` is `Float32x4`). When the buffer stores an attribute
differently, say so with `[VertexFormat]`; the shader still sees the declared type:

```csharp
public partial struct VertexInput(
    vec2 position,
    vec2 uv,
    [VertexFormat(VertexInputFormat.Unorm8x4)] vec4 color // ImGui's RGBA8 color
);
```

The shader-side struct keeps `vec4 Color`, because the shader code is type-checked against it. The generator adds
`VertexInput.Packed`, which matches the buffer (`uint Color`, 20 bytes here), converts from the shader struct, packs
in its constructor, and is what `GetVertexBufferLayout` measures. The format's component type (float, uint, sint) and
count must match the declared type (WGSL022).

## Diagnostics

`WGSL0xx` diagnostics are defined in `WgslGeneratorDiagnostics.cs`. Tests are in `Tests/Generators`; they compile
every renderer shader together with its generated helpers.
