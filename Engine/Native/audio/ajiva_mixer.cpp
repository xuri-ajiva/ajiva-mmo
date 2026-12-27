#include "ajiva_mixer.h"

#include <atomic>
#include <cmath>
#include <new>

namespace
{
// The most frames mixed with one look at the commands. Volumes go to their new value over such a block, which also
// keeps sounds that stop or lose their voice from clicking.
constexpr uint32_t block_frames = 256;

constexpr float min_pitch = 1 / 64.0f, max_pitch = 64, max_volume = 16;

// Peaks above it are bent to stay below 1.
constexpr float limiter_knee = 0.8f;

// Below 1, as on headphones a sound in only one ear feels like it is inside of it.
constexpr float max_pan = 0.85f;

struct vec3
{
    float x, y, z;
};

struct ears
{
    float left, right;
};

struct sound
{
    const float* left;
    const float* right;
    const float* mono;
    uint32_t frames;
    uint32_t sample_rate;
    float near_distance;
    float far_distance;
};

struct voice
{
    const sound* source;
    // In frames of the sound.
    double cursor;
    // Grows with every sound that starts.
    uint64_t number;
    vec3 position;
    float volume;
    float pitch;
    // The volume in each ear that the last block ended with, and that this one goes to.
    ears gain;
    ears target;
    // How loud it is at the listener.
    float loudness;
    uint32_t loop;
    bool in_world;
    bool loops;
    bool stopped;
    bool is_new;
};

// If one is NaN, both give the second.
float min(float a, float b) { return a < b ? a : b; }
float max(float a, float b) { return a > b ? a : b; }
float dot(vec3 a, vec3 b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
vec3 to_vec3(const float* v) { return {v[0], v[1], v[2]}; }
bool is_silent(ears e) { return e.left == 0 && e.right == 0; }

bool is_quieter(const voice& a, const voice& b)
{
    return a.loudness != b.loudness ? a.loudness < b.loudness : a.number < b.number;
}

float attenuation(float distance, const sound& s)
{
    if (distance <= s.near_distance) return 1;
    if (!(distance < s.far_distance)) return 0;
    const float x = (distance - s.near_distance) / (s.far_distance - s.near_distance);
    return s.near_distance / distance * (1 - x * x);
}

// Both ears together have the same power for every direction. Straight ahead both are 1, so that a sound at the
// listener is as loud as one that isn't in the world. Within the near distance a sound moves to the middle, so that it
// doesn't jump to the other ear when it passes the head.
ears pan(vec3 offset, float distance, vec3 right, float near_distance)
{
    const float side = max_pan * max(-1, min(1, dot(offset, right) / max(distance, near_distance)));
    return {std::sqrt(1 - side), std::sqrt(1 + side)};
}

float sample_at(const float* samples, int64_t index, uint32_t frames, bool loops)
{
    if (index >= 0 && index < frames) return samples[index];
    return loops ? samples[(index + frames) % frames] : 0;
}

// The value between two samples, on a cubic Hermite curve through its four neighbours.
inline float interpolate(const float* samples, double cursor, uint32_t frames, bool loops)
{
    const auto i = static_cast<uint32_t>(cursor);
    const auto t = static_cast<float>(cursor - i);
    float a, b = samples[i], c, d;
    if (i >= 1 && i + 2 < frames)
    {
        a = samples[i - 1];
        c = samples[i + 1];
        d = samples[i + 2];
    }
    else
    {
        a = sample_at(samples, static_cast<int64_t>(i) - 1, frames, loops);
        c = sample_at(samples, static_cast<int64_t>(i) + 1, frames, loops);
        d = sample_at(samples, static_cast<int64_t>(i) + 2, frames, loops);
    }

    return b + 0.5f * t * (c - a + t * (2 * a - 5 * b + 4 * c - d + t * (3 * (b - c) + d - a)));
}

double wrap(double cursor, uint32_t frames)
{
    if (cursor < frames) return cursor;
    const double wrapped = cursor - static_cast<double>(static_cast<uint64_t>(cursor / frames)) * frames;
    return wrapped >= 0 && wrapped < frames ? wrapped : 0;
}

float limit(float sample)
{
    const float size = std::fabs(sample);
    if (size <= limiter_knee) return sample;
    const float over = (size - limiter_knee) / (1 - limiter_knee);
    const float limited = limiter_knee + (1 - limiter_knee) * over / (1 + over);
    return sample < 0 ? -limited : limited;
}
}

struct ajiva_mixer
{
    // The commands, in a ring: `written` belongs to who submits, `read` to who mixes.
    ajiva_audio_command commands[AJIVA_MIXER_COMMANDS];
    alignas(64) std::atomic<uint32_t> written{0};
    alignas(64) std::atomic<uint32_t> read{0};

    std::atomic<uint32_t> heard{0};
    std::atomic<uint32_t> shared_count{0};
    std::atomic<uint32_t> dropped{0};

    // A sound is written before the first command that names it is, and never again.
    sound sounds[AJIVA_MIXER_SOUNDS]{};

    // From here on only for the thread that mixes.
    voice voices[AJIVA_MIXER_TRACKED];
    uint16_t order[AJIVA_MIXER_TRACKED];
    uint32_t count = 0;
    uint32_t max_voices;
    uint64_t started = 0;
    vec3 listener{0, 0, 0};
    vec3 right{1, 0, 0};
    float volume = 1;

    void mix(float* stereo, uint32_t frames, uint32_t sample_rate)
    {
        for (uint32_t i = 0; i < frames * 2; i++) stereo[i] = 0;

        take_commands();
        for (uint32_t i = 0; i < count; i++) place(voices[i]);
        silence_quietest();

        uint32_t now_heard = 0;
        for (uint32_t i = count; i-- > 0;)
        {
            voice& v = voices[i];
            // A sound that plays once begins at full volume, or its attack would be gone.
            if (v.is_new && !v.loops) v.gain = v.target;
            v.is_new = false;
            if (!is_silent(v.target)) now_heard++;
            if (!mix_voice(v, stereo, frames, sample_rate) || v.stopped) remove(i);
        }

        for (uint32_t i = 0; i < frames * 2; i++) stereo[i] = limit(stereo[i]);
        heard.store(now_heard, std::memory_order_relaxed);
        shared_count.store(count, std::memory_order_relaxed);
    }

private:
    void take_commands()
    {
        uint32_t at = read.load(std::memory_order_relaxed);
        const uint32_t end = written.load(std::memory_order_acquire);
        for (; at != end; at++) apply(commands[at % AJIVA_MIXER_COMMANDS]);
        read.store(at, std::memory_order_release);
    }

    void apply(const ajiva_audio_command& c)
    {
        switch (c.kind)
        {
        case AJIVA_AUDIO_RESET:
            count = 0;
            break;
        case AJIVA_AUDIO_PLAY:
        case AJIVA_AUDIO_LOOP:
            start(c);
            break;
        case AJIVA_AUDIO_CHANGE:
            if (voice* v = find_loop(c.loop)) set_state(*v, c);
            break;
        case AJIVA_AUDIO_STOP:
            if (voice* v = find_loop(c.loop)) v->stopped = true;
            break;
        case AJIVA_AUDIO_LISTENER:
            listener = to_vec3(c.position);
            right = to_vec3(c.right);
            break;
        case AJIVA_AUDIO_VOLUME:
            volume = max(min(max_volume, c.volume), 0);
            break;
        }
    }

    static void set_state(voice& v, const ajiva_audio_command& c)
    {
        v.in_world = c.in_world != 0;
        v.position = to_vec3(c.position);
        v.volume = c.volume;
        v.pitch = c.pitch;
    }

    voice* find_loop(uint32_t loop)
    {
        for (uint32_t i = 0; i < count; i++)
            if (voices[i].loops && voices[i].loop == loop) return &voices[i];
        return nullptr;
    }

    void start(const ajiva_audio_command& c)
    {
        if (c.sound >= AJIVA_MIXER_SOUNDS || sounds[c.sound].frames == 0) return;
        voice v{};
        v.source = &sounds[c.sound];
        v.number = started++;
        v.loop = c.loop;
        v.loops = c.kind == AJIVA_AUDIO_LOOP;
        v.is_new = true;
        set_state(v, c);
        place(v);
        if (!v.loops && v.loudness == 0) return;

        if (count == AJIVA_MIXER_TRACKED)
        {
            dropped.fetch_add(1, std::memory_order_relaxed);
            const int32_t quietest = quietest_that_plays_once();
            if (quietest < 0 || (!v.loops && v.loudness < voices[quietest].loudness)) return;
            remove(static_cast<uint32_t>(quietest));
        }

        voices[count++] = v;
    }

    int32_t quietest_that_plays_once() const
    {
        int32_t quietest = -1;
        for (uint32_t i = 0; i < count; i++)
            if (!voices[i].loops && (quietest < 0 || is_quieter(voices[i], voices[quietest])))
                quietest = static_cast<int32_t>(i);
        return quietest;
    }

    void remove(uint32_t index) { voices[index] = voices[--count]; }

    // Works out how loud it is at the listener.
    void place(voice& v) const
    {
        float gain = min(max_volume, v.volume);
        ears e{1, 1};
        if (v.in_world)
        {
            const vec3 offset{v.position.x - listener.x, v.position.y - listener.y, v.position.z - listener.z};
            const float distance = std::sqrt(dot(offset, offset));
            gain *= attenuation(distance, *v.source);
            e = pan(offset, distance, right, v.source->near_distance);
        }

        // Also false for NaN, which would silence everything from here on.
        const bool audible = gain > 0 && !v.stopped && e.left >= 0 && e.right >= 0;
        v.loudness = audible ? gain : 0;
        v.target = audible ? ears{e.left * gain * volume, e.right * gain * volume} : ears{0, 0};
    }

    // Moves the max_voices loudest to the front of `order` and silences the others.
    void silence_quietest()
    {
        if (count <= max_voices) return;
        for (uint32_t i = 0; i < count; i++) order[i] = static_cast<uint16_t>(i);
        uint32_t low = 0, high = count - 1;
        while (low < high)
        {
            const voice& pivot = voices[order[low + (high - low) / 2]];
            uint32_t i = low, j = high;
            for (;;)
            {
                while (is_quieter(pivot, voices[order[i]])) i++;
                while (is_quieter(voices[order[j]], pivot)) j--;
                if (i >= j) break;
                const uint16_t swapped = order[i];
                order[i++] = order[j];
                order[j--] = swapped;
            }

            if (max_voices <= j) high = j;
            else low = j + 1;
        }

        for (uint32_t i = max_voices; i < count; i++) voices[order[i]].target = {0, 0};
    }

    // Adds the next frames of a voice. False if it has come to its end.
    static bool mix_voice(voice& v, float* stereo, uint32_t frames, uint32_t sample_rate)
    {
        const sound& s = *v.source;
        const float* left = v.in_world ? s.mono : s.left;
        const float* right = v.in_world ? s.mono : s.right;
        const float pitch = v.pitch >= min_pitch ? min(v.pitch, max_pitch) : min_pitch;
        const double step = static_cast<double>(pitch) * s.sample_rate / sample_rate;
        double cursor = v.cursor;

        if (is_silent(v.gain) && is_silent(v.target))
        {
            cursor += step * frames;
        }
        else
        {
            ears gain = v.gain;
            const ears change{(v.target.left - gain.left) / static_cast<float>(frames),
                (v.target.right - gain.right) / static_cast<float>(frames)};
            for (uint32_t i = 0; i < frames; i++)
            {
                if (cursor >= s.frames)
                {
                    if (!v.loops) break;
                    cursor = wrap(cursor, s.frames);
                }

                const float l = interpolate(left, cursor, s.frames, v.loops);
                const float r = left == right ? l : interpolate(right, cursor, s.frames, v.loops);
                stereo[i * 2] += l * gain.left;
                stereo[i * 2 + 1] += r * gain.right;
                gain.left += change.left;
                gain.right += change.right;
                cursor += step;
            }

            v.gain = v.target;
        }

        v.cursor = v.loops ? wrap(cursor, s.frames) : cursor;
        return v.cursor < s.frames;
    }
};

uint32_t ajiva_audio_abi_version(void) { return AJIVA_AUDIO_ABI_VERSION; }

uint32_t ajiva_mixer_bytes(void) { return sizeof(ajiva_mixer) + alignof(ajiva_mixer); }

ajiva_mixer* ajiva_mixer_init(void* memory, uint32_t max_voices)
{
    const uintptr_t alignment = alignof(ajiva_mixer);
    auto* mixer = new (reinterpret_cast<void*>((reinterpret_cast<uintptr_t>(memory) + alignment - 1) & ~(alignment - 1)))
        ajiva_mixer;
    mixer->max_voices = max_voices < 1 ? 1 : max_voices > AJIVA_MIXER_TRACKED ? AJIVA_MIXER_TRACKED : max_voices;
    return mixer;
}

uint32_t ajiva_mixer_set_sound(ajiva_mixer* mixer, uint32_t index, const float* left, const float* right,
    const float* mono, uint32_t frames, uint32_t sample_rate, float near_distance, float far_distance)
{
    if (index >= AJIVA_MIXER_SOUNDS) return 0;
    mixer->sounds[index] = {left, right, mono, frames, sample_rate, near_distance, far_distance};
    return 1;
}

uint32_t ajiva_mixer_submit(ajiva_mixer* mixer, const ajiva_audio_command* command, uint32_t keep_free)
{
    const uint32_t written = mixer->written.load(std::memory_order_relaxed);
    const uint32_t used = written - mixer->read.load(std::memory_order_acquire);
    if (used + keep_free >= AJIVA_MIXER_COMMANDS) return 0;
    mixer->commands[written % AJIVA_MIXER_COMMANDS] = *command;
    mixer->written.store(written + 1, std::memory_order_release);
    return 1;
}

void ajiva_mixer_mix(ajiva_mixer* mixer, float* stereo, uint32_t frames, uint32_t sample_rate)
{
    while (frames > 0)
    {
        const uint32_t block = frames < block_frames ? frames : block_frames;
        mixer->mix(stereo, block, sample_rate);
        stereo += block * 2;
        frames -= block;
    }
}

void ajiva_mixer_get_stats(const ajiva_mixer* mixer, ajiva_mixer_stats* stats)
{
    stats->heard = mixer->heard.load(std::memory_order_relaxed);
    stats->tracked = mixer->shared_count.load(std::memory_order_relaxed);
    stats->dropped = mixer->dropped.load(std::memory_order_relaxed);
}
