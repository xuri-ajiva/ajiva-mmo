using System.Numerics;
using Engine.Client.Audio;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Common.Core.Systems;

namespace Engine.Client.Core.Game;

/// <summary>Puts the listener where the player's camera is, in every update.</summary>
public sealed class CameraListener(IAudio audio, ICamera camera, PeriodicUpdater updater) : IHostedService
{
    private PeriodicUpdater.UpdateHandle? _updateHandle;

    /// <summary>The ears of someone who looks through this camera.</summary>
    public static AudioListener Of(in CameraView view)
    {
        var matrix = view.ViewMatrix;
        return new AudioListener(view.Position, new Vector3(matrix.M11, matrix.M21, matrix.M31));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _updateHandle = updater.RegisterUpdate(UpdateCycle.Update, _ => audio.SetListener(Of(camera.View)));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _updateHandle?.Dispose();
        return Task.CompletedTask;
    }
}
