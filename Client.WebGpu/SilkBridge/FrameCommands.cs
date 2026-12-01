using JetBrains.Annotations;
using Silk.NET.WebGPU;
using Silk.NET.WebGPU.Safe;
using ComputePassTimestampWrites = Silk.NET.WebGPU.Safe.ComputePassTimestampWrites;
using RenderPassColorAttachment = Silk.NET.WebGPU.Safe.RenderPassColorAttachment;
using RenderPassDepthStencilAttachment = Silk.NET.WebGPU.Safe.RenderPassDepthStencilAttachment;
using RenderPassTimestampWrites = Silk.NET.WebGPU.Safe.RenderPassTimestampWrites;

// PROTOTYPE: Silk-side frame scopes for Client.Renderer until it is ported to WebGPUSharp (docs/webgpu-plan.md,
// step 5). The WebGPUSharp encoders are IDisposable themselves, so this folder is deleted then.
namespace Client.WebGpu.SilkBridge;

public static class FrameCommands
{
    extension(DevicePtr device)
    {
        /// <summary>Starts command encoding. Keep the returned owner in a using scope.</summary>
        public CommandRecording EncodeCommands(string? label = null) =>
            new(device.CreateCommandEncoder(label));
    }

    extension(CommandRecording recording)
    {
        /// <summary>Begins a pass that must be disposed before submitting the recording.</summary>
        public RenderPass BeginRenderPass(
            scoped ReadOnlySpan<RenderPassColorAttachment> colorAttachments,
            RenderPassTimestampWrites? timestampWrites,
            RenderPassDepthStencilAttachment? depthStencilAttachment,
            QuerySetPtr? occlusionQuerySet,
            uint? maxDrawCount = null,
            string? label = null) =>
            new(recording.Encoder.BeginRenderPass(colorAttachments, timestampWrites, depthStencilAttachment,
                occlusionQuerySet, maxDrawCount, label));

        /// <summary>Begins a compute pass that must be disposed before recording more commands.</summary>
        public ComputePass BeginComputePass(ComputePassTimestampWrites? timestampWrites, string? label = null) =>
            new(recording.Encoder.BeginComputePass(timestampWrites, label));

        /// <summary>Finishes and submits this recording once, after its passes have ended.</summary>
        public void Submit(QueuePtr queue, string? label = null)
        {
            var commands = recording.Encoder.Finish(label);
            try
            {
                queue.Submit(commands);
            }
            finally
            {
                commands.Release();
            }
        }
    }
}

/// <summary>Owns one command encoder. Keep the owner in a single scope and borrow its encoder for raw commands.</summary>
[MustDisposeResource]
public readonly ref struct CommandRecording : IDisposable
{
    internal CommandRecording(CommandEncoderPtr encoder) => Encoder = encoder;

    public CommandEncoderPtr Encoder { get; }
    public void Dispose() => Encoder.Release();
}

/// <summary>Owns a render pass and ends it on disposal. Borrow the encoder for draw calls.</summary>
[MustDisposeResource]
public readonly ref struct RenderPass : IDisposable
{
    internal RenderPass(RenderPassEncoderPtr encoder) => Encoder = encoder;

    public RenderPassEncoderPtr Encoder { get; }
    public unsafe bool IsValid => (RenderPassEncoder*)Encoder != null;

    public void Dispose()
    {
        if (!IsValid) return;
        try
        {
            Encoder.End();
        }
        finally
        {
            Encoder.Release();
        }
    }
}

/// <summary>Owns a compute pass and ends it on disposal. Borrow the encoder for dispatch calls.</summary>
[MustDisposeResource]
public readonly ref struct ComputePass : IDisposable
{
    internal ComputePass(ComputePassEncoderPtr encoder) => Encoder = encoder;

    public ComputePassEncoderPtr Encoder { get; }

    public void Dispose()
    {
        try
        {
            Encoder.End();
        }
        finally
        {
            Encoder.Release();
        }
    }
}
