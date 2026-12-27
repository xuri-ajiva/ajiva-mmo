using Engine.Client.Audio.Device;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Engine.Client.Audio;

public static class AudioServices
{
    /// <summary>Adds <see cref="IAudio"/> on an audio device, or one that is silent if the settings turn it off.</summary>
    public static IServiceCollection AddAudioDevice(this IServiceCollection services, IConfiguration configuration) =>
        services.AddAudio<AudioDeviceBackend>(configuration);

    /// <summary>Adds <see cref="IAudio"/> with a backend, or one that is silent if the settings turn it off.</summary>
    public static IServiceCollection AddAudio<TBackend>(this IServiceCollection services, IConfiguration configuration)
        where TBackend : class, IAudioBackend
    {
        var settings = configuration.GetSection(AudioConfiguration.Section).Get<AudioConfiguration>() ?? new AudioConfiguration();
        if (!settings.Enabled) return services.AddSingleton<IAudio, NoAudio>();

        services.AddSingleton(settings);
        services.AddSingleton<IAudioBackend, TBackend>();
        services.AddSingleton<AudioPlayer>();
        return services.AddSingleton<IAudio>(provider => provider.GetRequiredService<AudioPlayer>());
    }
}
