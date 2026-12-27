using System;
using System.Collections.Generic;

namespace Engine.Client.Renderer.Wgsl;

public interface IWgslShader
{
    public string ShaderSource { get; }

    /// <summary>
    /// The 1-based line in <see cref="ShaderSourceFile"/> that each line of <see cref="ShaderSource"/> was generated
    /// from, indexed by WGSL line - 1. 0 marks generated lines without a C# origin. Lines only, no columns.
    /// </summary>
    public ReadOnlySpan<int> ShaderSourceMap { get; }

    /// <summary>The C# file the shader was generated from, as the compiler saw its path; empty when it had none.</summary>
    public string ShaderSourceFile { get; }

    /// <summary>C# files of the <c>[GenerateWgsl]</c> types directly imported by this shader, for hot reload.</summary>
    public IReadOnlyList<string> ShaderImportFiles => [];

    /// <summary>
    /// Identifies the generated C# side of the shader: bind group and vertex layouts, structs, entry points and colour
    /// targets. Two builds of a shader with the same hash differ only in WGSL that the same layout code fits, such as
    /// function bodies, so <see cref="WithSource"/> can take the other's text.
    /// </summary>
    public ulong InterfaceHash { get; }

    /// <summary>
    /// The same shader with <paramref name="wgsl"/> as its source and no source map, for WGSL built elsewhere with the
    /// same <see cref="InterfaceHash"/>. A new instance, so pipelines built from this one see the change.
    /// </summary>
    public IWgslShader WithSource(string wgsl);
}
