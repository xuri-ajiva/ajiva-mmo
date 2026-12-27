// C# declarations for ajiva_bcenc.h. Keep the two files in step: change a signature in both, and bump
// AJIVA_BCENC_ABI_VERSION and AbiVersion together. Compiled into Engine.Server.Core (see its .csproj).
using System.Runtime.InteropServices;

namespace Ajiva.Native;

internal static unsafe partial class BcEnc
{
    public const string Library = "ajiva_bcenc";

    /// <summary>AJIVA_BCENC_ABI_VERSION of the header these declarations match.</summary>
    public const uint AbiVersion = 1;

    [LibraryImport(Library, EntryPoint = "ajiva_bcenc_abi_version")]
    public static partial uint AbiVersionOfLibrary();

    [LibraryImport(Library, EntryPoint = "ajiva_bcenc_bc7")]
    public static partial void EncodeBc7(byte* blocks, byte* pixels, uint count, uint uberLevel, int perceptual);

    [LibraryImport(Library, EntryPoint = "ajiva_bcenc_bc5")]
    public static partial void EncodeBc5(byte* blocks, byte* pixels, uint count);

    [LibraryImport(Library, EntryPoint = "ajiva_bcenc_bc4")]
    public static partial void EncodeBc4(byte* blocks, byte* pixels, uint count);

    [LibraryImport(Library, EntryPoint = "ajiva_bcdec_bc7")]
    public static partial int DecodeBc7(byte* pixels, byte* blocks, uint count);

    [LibraryImport(Library, EntryPoint = "ajiva_bcdec_bc5")]
    public static partial void DecodeBc5(byte* pixels, byte* blocks, uint count);

    [LibraryImport(Library, EntryPoint = "ajiva_bcdec_bc4")]
    public static partial void DecodeBc4(byte* pixels, byte* blocks, uint count);
}
