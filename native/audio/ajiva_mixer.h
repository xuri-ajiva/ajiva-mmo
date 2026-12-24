// Mixes all playing sounds to stereo. The same source runs on the desktop (in ajiva_audio, on the thread of the audio
// device) and in the browser (as a WebAssembly module in an AudioWorklet), so it uses no library, no device and no
// clock, and never allocates: the caller brings all memory. The same commands always give the same samples.
//
// Which sounds are heard: the max_voices loudest at the listener, by volume and distance; of equally loud ones the
// newest. The others go on silently and are heard again once they are among them. Up to AJIVA_MIXER_TRACKED sounds are
// kept at all. Beyond that the quietest that plays once is dropped for good, which can be the new one; loops are never
// dropped for others.
//
// Two sides use a mixer at the same time without waiting for each other: one thread at a time submits commands and
// sounds, one mixes. The C# declarations are in AudioNative.cs next to this file; change both together.
#pragma once

#include <stdint.h>

#if defined(AJIVA_AUDIO_STATIC)
#  define AJIVA_AUDIO_API
#elif defined(__wasm__)
#  define AJIVA_AUDIO_API __attribute__((visibility("default")))
#elif defined(_WIN32)
#  if defined(AJIVA_AUDIO_IMPLEMENTATION)
#    define AJIVA_AUDIO_API __declspec(dllexport)
#  else
#    define AJIVA_AUDIO_API __declspec(dllimport)
#  endif
#else
#  define AJIVA_AUDIO_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

// Bumped when a signature, a struct or the meaning of a value changes.
#define AJIVA_AUDIO_ABI_VERSION 1

#define AJIVA_MIXER_TRACKED 256
#define AJIVA_MIXER_SOUNDS 1024
// A power of two.
#define AJIVA_MIXER_COMMANDS 4096

enum
{
    // Stops everything at once. Sounds stay loaded.
    AJIVA_AUDIO_RESET = 0,
    // Plays a sound once, at `position` if `in_world`.
    AJIVA_AUDIO_PLAY = 1,
    // Repeats a sound until AJIVA_AUDIO_STOP with the same `loop`.
    AJIVA_AUDIO_LOOP = 2,
    // Gives a loop a new `in_world`, `position`, `volume` and `pitch`.
    AJIVA_AUDIO_CHANGE = 3,
    AJIVA_AUDIO_STOP = 4,
    // `position` of the listener, and in `right` the unit vector from its left to its right ear.
    AJIVA_AUDIO_LISTENER = 5,
    // `volume` of everything.
    AJIVA_AUDIO_VOLUME = 6,
};

typedef struct ajiva_audio_command
{
    uint32_t kind;
    uint32_t sound;
    uint32_t loop;
    uint32_t in_world;
    float position[3];
    float volume;
    float right[3];
    float pitch;
} ajiva_audio_command;

typedef struct ajiva_mixer_stats
{
    // Sounds heard in the last block, and sounds playing at all.
    uint32_t heard;
    uint32_t tracked;
    // Sounds in reach that were cut off or never played because there were too many.
    uint32_t dropped;
} ajiva_mixer_stats;

typedef struct ajiva_mixer ajiva_mixer;

AJIVA_AUDIO_API uint32_t ajiva_audio_abi_version(void);

// How much memory a mixer needs, aligned to 16 bytes.
AJIVA_AUDIO_API uint32_t ajiva_mixer_bytes(void);
AJIVA_AUDIO_API ajiva_mixer* ajiva_mixer_init(void* memory, uint32_t max_voices);

// Makes a sound known under an index that wasn't used before. `left` and `right` are played for sounds that aren't in
// the world, `mono` for those that are; they may be the same. All have `frames` samples and stay in use for as long as
// the mixer. A sound in the world is at full volume up to the distance `near_distance`, then goes down with 1/distance
// and can't be heard from `far_distance` on. Returns 0 if the index is too large.
AJIVA_AUDIO_API uint32_t ajiva_mixer_set_sound(ajiva_mixer* mixer, uint32_t index, const float* left,
    const float* right, const float* mono, uint32_t frames, uint32_t sample_rate, float near_distance,
    float far_distance);

// Queues a command. Returns 0 if fewer than `keep_free` places would be left after it.
AJIVA_AUDIO_API uint32_t ajiva_mixer_submit(ajiva_mixer* mixer, const ajiva_audio_command* command, uint32_t keep_free);

// Writes the next frames, left and right in turn.
AJIVA_AUDIO_API void ajiva_mixer_mix(ajiva_mixer* mixer, float* stereo, uint32_t frames, uint32_t sample_rate);

AJIVA_AUDIO_API void ajiva_mixer_get_stats(const ajiva_mixer* mixer, ajiva_mixer_stats* stats);

#ifdef __cplusplus
}
#endif
