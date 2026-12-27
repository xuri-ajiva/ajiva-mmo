using WebGpuSharp;

namespace Engine.Client.WebGpu;

public static class GpuCommands
{
    extension(CommandEncoder commands)
    {
        /// <summary>Finishes the encoder and submits the command buffer. All passes must have ended.</summary>
        public void FinishAndSubmit(Queue queue)
        {
            using var commandBuffer = commands.Finish();
            queue.Submit(commandBuffer);
        }
    }
}
