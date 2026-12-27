using System.Runtime.InteropServices;

namespace Engine.Client.Renderer.Resources;

/// <summary>Packed 8-bit-per-channel RGBA texel matching <c>RGBA8Unorm</c> memory layout.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct Rgba32(u8 R, u8 G, u8 B, u8 A)
{
    public Rgba32(f32 r, f32 g, f32 b, f32 a)
        : this(ToByte(r), ToByte(g), ToByte(b), ToByte(a))
    {
    }

    private static u8 ToByte(f32 value) => (u8)Math.Clamp(MathF.Round(value * 255f), 0f, 255f);
}
