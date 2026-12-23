#include "ajiva_audio.h"

#include <atomic>
#include <cctype>
#include <cstdio>
#include <cstring>
#include <memory>
#include <string>

#if defined(_WIN32)
#  define MA_ENABLE_ONLY_SPECIFIC_BACKENDS
#  define MA_ENABLE_WASAPI
#endif
#define MA_NO_DECODING
#define MA_NO_ENCODING
#define MA_NO_GENERATION
#define MA_NO_RESOURCE_MANAGER
#define MA_NO_NODE_GRAPH
#define MA_NO_ENGINE
#define MINIAUDIO_IMPLEMENTATION
#include "miniaudio.h"

#if defined(_WIN32)
#  include <audioclient.h>
#endif

namespace
{
// Watches, on the audio thread, how far the device is behind the mixer.
class playback_clock
{
public:
    void before_block(ma_device* device, uint32_t frames)
    {
#if defined(_WIN32)
        auto* client = reinterpret_cast<IAudioClient*>(device->wasapi.pAudioClientPlayback);
        // miniaudio opens a new client when the default device changes.
        if (client != client_) follow(client);
        if (clock_ == nullptr) return;

        LARGE_INTEGER now;
        QueryPerformanceCounter(&now);
        if (runs_dry_at_ != 0 && now.QuadPart > runs_dry_at_) underruns.fetch_add(1, std::memory_order_relaxed);

        UINT32 queued = 0;
        client->GetCurrentPadding(&queued);
        // The first block waits for the device to start.
        runs_dry_at_ = queued == 0 ? 0
            : now.QuadPart + static_cast<int64_t>(queued) * ticks_per_second_ / device->playback.internalSampleRate;

        UINT64 position = 0;
        if (SUCCEEDED(clock_->GetPosition(&position, nullptr)) && position > 0)
        {
            const double played = static_cast<double>(position) / static_cast<double>(clock_frequency_);
            const double behind = static_cast<double>(mixed_) / device->sampleRate - played;
            latency_us.fetch_add(static_cast<int64_t>(behind * 1e6), std::memory_order_relaxed);
            latencies.fetch_add(1, std::memory_order_relaxed);
        }

        mixed_ += frames;
#else
        (void)device;
        (void)frames;
#endif
    }

    ~playback_clock()
    {
#if defined(_WIN32)
        if (clock_ != nullptr) clock_->Release();
#endif
    }

    std::atomic<int64_t> latency_us{0};
    std::atomic<uint32_t> latencies{0};
    std::atomic<uint32_t> underruns{0};

private:
#if defined(_WIN32)
    void follow(IAudioClient* client)
    {
        if (clock_ != nullptr) clock_->Release();
        clock_ = nullptr;
        client_ = client;
        mixed_ = 0;
        runs_dry_at_ = 0;
        LARGE_INTEGER frequency;
        QueryPerformanceFrequency(&frequency);
        ticks_per_second_ = frequency.QuadPart;
        if (client == nullptr || FAILED(client->GetService(__uuidof(IAudioClock), reinterpret_cast<void**>(&clock_)))
            || FAILED(clock_->GetFrequency(&clock_frequency_)) || clock_frequency_ == 0)
        {
            if (clock_ != nullptr) clock_->Release();
            clock_ = nullptr;
        }
    }

    IAudioClient* client_ = nullptr;
    IAudioClock* clock_ = nullptr;
    UINT64 clock_frequency_ = 0;
    int64_t ticks_per_second_ = 0;
    int64_t runs_dry_at_ = 0;
    uint64_t mixed_ = 0;
#endif
};

bool contains(const char* text, const char* part)
{
    const auto lower = [](const char* s) {
        std::string result(s);
        for (char& c : result) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
        return result;
    };
    return lower(text).find(lower(part)) != std::string::npos;
}
}

struct ajiva_audio_device
{
    ajiva_mixer* mixer = nullptr;
    ma_context context{};
    ma_device device{};
    bool has_context = false;
    bool has_device = false;
    std::atomic<bool> is_running{false};
    playback_clock clock;

    ~ajiva_audio_device()
    {
        if (has_device) ma_device_uninit(&device);
        if (has_context) ma_context_uninit(&context);
    }
};

static void on_data(ma_device* device, void* output, const void*, ma_uint32 frames)
{
    auto* self = static_cast<ajiva_audio_device*>(device->pUserData);
    self->clock.before_block(device, frames);
    ajiva_mixer_mix(self->mixer, static_cast<float*>(output), frames, device->sampleRate);
}

static void on_notification(const ma_device_notification* notification)
{
    auto* self = static_cast<ajiva_audio_device*>(notification->pDevice->pUserData);
    if (notification->type == ma_device_notification_type_started) self->is_running = true;
    if (notification->type == ma_device_notification_type_stopped) self->is_running = false;
}

ajiva_audio_device* ajiva_audio_open(ajiva_mixer* mixer, const char* name, uint32_t period_ms, char* error,
    uint32_t error_bytes)
{
    const auto fail = [&](const char* what, ma_result result) -> ajiva_audio_device* {
        std::snprintf(error, error_bytes, "%s: %s", what, ma_result_description(result));
        return nullptr;
    };

    auto self = std::make_unique<ajiva_audio_device>();
    self->mixer = mixer;
    if (const auto result = ma_context_init(nullptr, 0, nullptr, &self->context); result != MA_SUCCESS)
        return fail("No audio system", result);
    self->has_context = true;

    ma_device_config config = ma_device_config_init(ma_device_type_playback);
    ma_device_id id;
    if (name != nullptr && name[0] != 0)
    {
        ma_device_info* devices;
        ma_uint32 count;
        if (const auto result = ma_context_get_devices(&self->context, &devices, &count, nullptr, nullptr);
            result != MA_SUCCESS)
            return fail("The audio devices can't be listed", result);
        for (ma_uint32 i = 0; i < count && config.playback.pDeviceID == nullptr; i++)
        {
            if (!contains(devices[i].name, name)) continue;
            id = devices[i].id;
            config.playback.pDeviceID = &id;
        }

        if (config.playback.pDeviceID == nullptr) return fail("No audio device with that name", MA_NO_DEVICE);
    }

    config.playback.format = ma_format_f32;
    config.playback.channels = 2;
    // Left and right only go to the front speakers of a device with more.
    config.playback.channelMixMode = ma_channel_mix_mode_simple;
    // The device's own, which Windows only gives short periods for.
    config.sampleRate = 0;
    config.wasapi.noAutoConvertSRC = MA_TRUE;
    config.wasapi.usage = ma_wasapi_usage_pro_audio;
    config.performanceProfile = ma_performance_profile_low_latency;
    config.periodSizeInMilliseconds = period_ms;
    config.noPreSilencedOutputBuffer = MA_TRUE;
    config.noClip = MA_TRUE;
    config.noFixedSizedCallback = MA_TRUE;
    config.dataCallback = on_data;
    config.notificationCallback = on_notification;
    config.pUserData = self.get();
    if (const auto result = ma_device_init(&self->context, &config, &self->device); result != MA_SUCCESS)
        return fail("The audio device can't be opened", result);
    self->has_device = true;
    if (const auto result = ma_device_start(&self->device); result != MA_SUCCESS)
        return fail("The audio device can't be started", result);
    return self.release();
}

void ajiva_audio_close(ajiva_audio_device* device) { delete device; }

void ajiva_audio_get_info(ajiva_audio_device* device, ajiva_audio_device_info* info)
{
    std::memset(info, 0, sizeof(*info));
    ma_device_get_name(&device->device, ma_device_type_playback, info->name, sizeof(info->name), nullptr);
    info->sample_rate = device->device.sampleRate;
    info->channels = device->device.playback.internalChannels;
    info->period_frames = device->device.playback.internalPeriodSizeInFrames;
#if defined(_WIN32)
    info->buffer_frames = device->device.wasapi.actualBufferSizeInFramesPlayback;
#endif
    const uint32_t count = device->clock.latencies.exchange(0);
    const int64_t latency = device->clock.latency_us.exchange(0);
    info->latency_ms = count == 0 ? 0 : static_cast<float>(static_cast<double>(latency) / count / 1000);
    info->underruns = device->clock.underruns.load();
    info->is_running = device->is_running ? 1 : 0;
}
