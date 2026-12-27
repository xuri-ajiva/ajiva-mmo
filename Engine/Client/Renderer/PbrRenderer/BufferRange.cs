using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.Renderer.PbrRenderer;

public record struct BufferRange(Buffer Buffer, u64 Offset, u64 Size);
