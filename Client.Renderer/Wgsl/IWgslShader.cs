using System;

namespace Client.Wgsl;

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
}
