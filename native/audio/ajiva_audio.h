// Plays a mixer on an audio device of the desktop. Mixing happens on a thread of its own, which never enters .NET and so
// isn't stopped by its garbage collector.
//
// Functions may be called from any thread, but not at the same time for one device. The C# declarations are in
// AudioNative.cs next to this file; change both together.
#pragma once

#include "ajiva_mixer.h"

#ifdef __cplusplus
extern "C" {
#endif

typedef struct ajiva_audio_device ajiva_audio_device;

typedef struct ajiva_audio_device_info
{
    char name[256];
    uint32_t sample_rate;
    uint32_t channels;
    // What the device takes at once.
    uint32_t period_frames;
    // What is queued for it each time.
    uint32_t queue_frames;
    // From mixing a frame until the device plays it, averaged since the last call; 0 if unknown.
    float latency_ms;
    // How often the device ran out of frames, which is audible.
    uint32_t underruns;
    // 0 once playing has ended: the device was unplugged, or another is the default now. It has to be opened again then.
    uint32_t is_running;
} ajiva_audio_device_info;

// Opens the default device, or the first whose name contains `name` (UTF-8, any case) if that isn't null or empty.
// The device takes frames in the shortest periods it can. At least `queue_ms` are queued for it each time, and at least
// one period. The mixer must live until the device is closed.
// Returns null if it fails, with the reason in `error`.
AJIVA_AUDIO_API ajiva_audio_device* ajiva_audio_open(ajiva_mixer* mixer, const char* name, float queue_ms, char* error,
    uint32_t error_bytes);
AJIVA_AUDIO_API void ajiva_audio_close(ajiva_audio_device* device);
AJIVA_AUDIO_API void ajiva_audio_get_info(ajiva_audio_device* device, ajiva_audio_device_info* info);

#ifdef __cplusplus
}
#endif
