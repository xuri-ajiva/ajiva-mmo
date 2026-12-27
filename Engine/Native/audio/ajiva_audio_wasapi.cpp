// ajiva_audio.h on Windows: shared mode with the short periods of IAudioClient3.
#include "ajiva_audio.h"

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <audioclient.h>
#include <avrt.h>
#include <mmdeviceapi.h>
#include <mmreg.h>
#include <ks.h>
#include <ksmedia.h>
// Makes the next header define its keys instead of declaring them.
#include <initguid.h>
#include <functiondiscoverykeys_devpkey.h>
#include <wrl/client.h>
#include <wrl/implements.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <memory>
#include <string>
#include <thread>
#include <vector>

using Microsoft::WRL::ClassicCom;
using Microsoft::WRL::ComPtr;
using Microsoft::WRL::Make;
using Microsoft::WRL::RuntimeClass;
using Microsoft::WRL::RuntimeClassFlags;

namespace
{
// A device that takes nothing for this long is gone, whatever it says.
constexpr DWORD lost_after_ms = 2000;

// Devices that take any number of frames are mostly virtual ones with a timer. Some of those offer less than they can
// keep up with, and count in whole milliseconds (SteelSeries Sonar takes 2.5 ms of sound every 2 ms).
constexpr uint32_t shortest_free_period_ms = 3;

struct audio_error
{
    const char* what;
    HRESULT result;
};

void check(HRESULT result, const char* what)
{
    if (FAILED(result)) throw audio_error{what, result};
}

class event_handle
{
public:
    explicit event_handle(bool stays_set) : handle_(CreateEventW(nullptr, stays_set, FALSE, nullptr))
    {
        if (handle_ == nullptr) throw audio_error{"No event could be made", HRESULT_FROM_WIN32(GetLastError())};
    }

    ~event_handle() { CloseHandle(handle_); }
    event_handle(const event_handle&) = delete;
    event_handle& operator=(const event_handle&) = delete;
    void set() const { SetEvent(handle_); }
    HANDLE get() const { return handle_; }

private:
    HANDLE handle_;
};

struct com_apartment
{
    com_apartment() { check(CoInitializeEx(nullptr, COINIT_MULTITHREADED), "COM can't be used"); }
    ~com_apartment() { CoUninitialize(); }
};

// Ends playing when another device becomes the default one.
class default_device_listener : public RuntimeClass<RuntimeClassFlags<ClassicCom>, IMMNotificationClient>
{
public:
    explicit default_device_listener(const event_handle& ended) : ended_(ended) {}

    STDMETHODIMP OnDefaultDeviceChanged(EDataFlow flow, ERole role, LPCWSTR) override
    {
        if (flow == eRender && role == eConsole) ended_.set();
        return S_OK;
    }

    STDMETHODIMP OnDeviceStateChanged(LPCWSTR, DWORD) override { return S_OK; }
    STDMETHODIMP OnDeviceAdded(LPCWSTR) override { return S_OK; }
    STDMETHODIMP OnDeviceRemoved(LPCWSTR) override { return S_OK; }
    STDMETHODIMP OnPropertyValueChanged(LPCWSTR, const PROPERTYKEY) override { return S_OK; }

private:
    const event_handle& ended_;
};

std::wstring name_of(IMMDevice* device)
{
    ComPtr<IPropertyStore> properties;
    check(device->OpenPropertyStore(STGM_READ, &properties), "The audio device has no properties");
    PROPVARIANT value;
    PropVariantInit(&value);
    check(properties->GetValue(PKEY_Device_FriendlyName, &value), "The audio device has no name");
    std::wstring name = value.vt == VT_LPWSTR ? value.pwszVal : L"";
    PropVariantClear(&value);
    return name;
}

std::wstring to_wide(const char* text)
{
    std::wstring wide(MultiByteToWideChar(CP_UTF8, 0, text, -1, nullptr, 0), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, text, -1, wide.data(), static_cast<int>(wide.size()));
    wide.resize(wide.empty() ? 0 : wide.size() - 1);
    return wide;
}

bool contains(const std::wstring& text, const std::wstring& part)
{
    return FindStringOrdinal(FIND_FROMSTART, text.c_str(), static_cast<int>(text.size()), part.c_str(),
        static_cast<int>(part.size()), TRUE) >= 0;
}

ComPtr<IMMDevice> find_device(IMMDeviceEnumerator* enumerator, const std::wstring& name)
{
    ComPtr<IMMDevice> device;
    if (name.empty())
    {
        check(enumerator->GetDefaultAudioEndpoint(eRender, eConsole, &device), "There is no audio device");
        return device;
    }

    ComPtr<IMMDeviceCollection> devices;
    check(enumerator->EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, &devices), "The audio devices can't be listed");
    UINT count = 0;
    check(devices->GetCount(&count), "The audio devices can't be listed");
    for (UINT i = 0; i < count; i++)
    {
        check(devices->Item(i, device.ReleaseAndGetAddressOf()), "The audio devices can't be listed");
        if (contains(name_of(device.Get()), name)) return device;
    }

    throw audio_error{"No audio device has that name", HRESULT_FROM_WIN32(ERROR_NOT_FOUND)};
}

bool is_float(const WAVEFORMATEX& format)
{
    if (format.wBitsPerSample != 32) return false;
    if (format.wFormatTag == WAVE_FORMAT_IEEE_FLOAT) return true;
    return format.wFormatTag == WAVE_FORMAT_EXTENSIBLE
        && reinterpret_cast<const WAVEFORMATEXTENSIBLE&>(format).SubFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
}
}

struct ajiva_audio_device
{
    ajiva_audio_device(ajiva_mixer* mixer, const char* name, float queue_ms)
        : mixer_(mixer), wanted_name_(name == nullptr ? L"" : to_wide(name)), queue_ms_(queue_ms)
    {
        thread_ = std::thread([this] { run(); });
        WaitForSingleObject(opened_.get(), INFINITE);
        if (is_running_) return;
        thread_.join();
        throw error_;
    }

    ~ajiva_audio_device()
    {
        ended_.set();
        if (thread_.joinable()) thread_.join();
    }

    void get_info(ajiva_audio_device_info& info)
    {
        std::memcpy(info.name, name_, sizeof(name_));
        info.sample_rate = sample_rate_;
        info.channels = channels_;
        info.period_frames = period_frames_;
        info.queue_frames = queue_frames_;
        const uint32_t count = latency_count_.exchange(0);
        const int64_t sum = latency_sum_us_.exchange(0);
        info.latency_ms = count == 0 ? 0 : static_cast<float>(static_cast<double>(sum) / count / 1000);
        info.underruns = underruns_;
        info.is_running = is_running_ ? 1 : 0;
    }

private:
    void run()
    {
        try
        {
            const com_apartment com;
            ComPtr<IMMDeviceEnumerator> enumerator;
            check(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&enumerator)),
                "There is no audio system");
            open(find_device(enumerator.Get(), wanted_name_).Get());

            ComPtr<default_device_listener> listener;
            if (wanted_name_.empty())
            {
                listener = Make<default_device_listener>(ended_);
                check(enumerator->RegisterEndpointNotificationCallback(listener.Get()), "The default device can't be watched");
            }

            DWORD task = 0;
            const HANDLE priority = AvSetMmThreadCharacteristicsW(L"Pro Audio", &task);
            try
            {
                play();
            }
            catch (const audio_error& e)
            {
                error_ = e;
            }

            if (priority != nullptr) AvRevertMmThreadCharacteristics(priority);
            // It returns only after a call that is under way, so `ended_` isn't used any more.
            if (listener != nullptr) enumerator->UnregisterEndpointNotificationCallback(listener.Get());
            client_.Reset();
            render_.Reset();
            clock_.Reset();
        }
        catch (const audio_error& e)
        {
            error_ = e;
        }

        is_running_ = false;
        opened_.set();
    }

    void open(IMMDevice* device)
    {
        const std::wstring name = name_of(device);
        WideCharToMultiByte(CP_UTF8, 0, name.c_str(), -1, name_, sizeof(name_) - 1, nullptr, nullptr);

        check(device->Activate(__uuidof(IAudioClient3), CLSCTX_ALL, nullptr, &client_), "The audio device can't be used");
        WAVEFORMATEX* mix_format = nullptr;
        check(client_->GetMixFormat(&mix_format), "The audio device has no format");
        const std::unique_ptr<WAVEFORMATEX, decltype(&CoTaskMemFree)> format(mix_format, CoTaskMemFree);
        if (!is_float(*format)) throw audio_error{"The audio device doesn't take floats", AUDCLNT_E_UNSUPPORTED_FORMAT};
        sample_rate_ = format->nSamplesPerSec;
        channels_ = format->nChannels;

        UINT32 usual, step, shortest, longest;
        check(client_->GetSharedModeEnginePeriod(format.get(), &usual, &step, &shortest, &longest),
            "The audio device has no periods");
        const uint32_t free_period = sample_rate_ * shortest_free_period_ms / 1000;
        if (free_period > shortest && free_period <= longest && free_period % step == 0) shortest = free_period;
        period_frames_ = shortest;
        HRESULT result = client_->InitializeSharedAudioStream(AUDCLNT_STREAMFLAGS_EVENTCALLBACK, shortest, format.get(), nullptr);
        if (result == AUDCLNT_E_ENGINE_PERIODICITY_LOCKED)
        {
            // Another program has set the period for as long as it plays.
            WAVEFORMATEX* current_format = nullptr;
            check(client_->GetCurrentSharedModeEnginePeriod(&current_format, &period_frames_), "The audio device has no period");
            CoTaskMemFree(current_format);
            result = client_->InitializeSharedAudioStream(AUDCLNT_STREAMFLAGS_EVENTCALLBACK, period_frames_, format.get(), nullptr);
        }

        check(result, "The audio device can't be opened");
        UINT32 capacity = 0;
        check(client_->GetBufferSize(&capacity), "The audio device has no buffer");
        const auto wanted = static_cast<uint32_t>(std::ceil(queue_ms_ * sample_rate_ / 1000));
        queue_frames_ = std::min(capacity, std::max(period_frames_, wanted));
        check(client_->SetEventHandle(wants_more_.get()), "The audio device doesn't say when it wants more");
        check(client_->GetService(IID_PPV_ARGS(&render_)), "The audio device can't be written to");
        check(client_->GetService(IID_PPV_ARGS(&clock_)), "The audio device has no clock");
        check(clock_->GetFrequency(&clock_frequency_), "The audio device has no clock");
        stereo_.resize(static_cast<size_t>(capacity) * 2);
    }

    void play()
    {
        fill();
        check(client_->Start(), "The audio device can't be started");
        is_running_ = true;
        opened_.set();

        const HANDLE handles[] = {ended_.get(), wants_more_.get()};
        for (;;)
        {
            const DWORD woken_by = WaitForMultipleObjects(2, handles, FALSE, lost_after_ms);
            if (woken_by != WAIT_OBJECT_0 + 1) break;
            fill();
        }

        client_->Stop();
    }

    void fill()
    {
        UINT32 queued = 0;
        check(client_->GetCurrentPadding(&queued), "The audio device is gone");
        if (queued >= queue_frames_) return;
        const uint32_t frames = queue_frames_ - queued;
        watch_clock();

        BYTE* buffer = nullptr;
        check(render_->GetBuffer(frames, &buffer), "The audio device is gone");
        auto* output = reinterpret_cast<float*>(buffer);
        if (channels_ == 2)
        {
            ajiva_mixer_mix(mixer_, output, frames, sample_rate_);
        }
        else
        {
            ajiva_mixer_mix(mixer_, stereo_.data(), frames, sample_rate_);
            spread(output, frames);
        }

        check(render_->ReleaseBuffer(frames, 0), "The audio device is gone");
        written_ += frames;
    }

    // Left and right are always the first two channels; the others stay silent.
    void spread(float* output, uint32_t frames) const
    {
        for (uint32_t i = 0; i < frames; i++, output += channels_)
        {
            const float left = stereo_[i * 2], right = stereo_[i * 2 + 1];
            if (channels_ == 1)
            {
                output[0] = (left + right) / 2;
                continue;
            }

            output[0] = left;
            output[1] = right;
            for (uint32_t c = 2; c < channels_; c++) output[c] = 0;
        }
    }

    // Compares what the device has played with what was written, and with the time.
    void watch_clock()
    {
        UINT64 position = 0, measured_at = 0;
        if (clock_->GetPosition(&position, &measured_at) != S_OK || position == 0) return;
        const double played = static_cast<double>(position) / static_cast<double>(clock_frequency_);

        LARGE_INTEGER now, frequency;
        QueryPerformanceCounter(&now);
        QueryPerformanceFrequency(&frequency);
        const double measured = static_cast<double>(measured_at) / 1e7;
        const double since = static_cast<double>(now.QuadPart) / static_cast<double>(frequency.QuadPart) - measured;
        const double latency = static_cast<double>(written_) / sample_rate_ - played - since;
        latency_sum_us_ += static_cast<int64_t>(latency * 1e6);
        latency_count_++;

        // While the device has nothing to play its position stands still, and it stays that much behind from then on.
        const double behind = measured - played;
        const double period = static_cast<double>(period_frames_) / sample_rate_;
        if (behind_ != 0 && behind > behind_ + period / 2)
        {
            underruns_++;
            behind_ = behind;
        }
        else
        {
            // The two clocks don't run equally fast.
            behind_ = behind_ == 0 ? behind : behind_ + (behind - behind_) * 0.05;
        }
    }

    ajiva_mixer* const mixer_;
    const std::wstring wanted_name_;
    const float queue_ms_;
    const event_handle ended_{true};
    const event_handle opened_{true};
    const event_handle wants_more_{false};

    // Written before `opened_` is set, by the audio thread like everything below.
    audio_error error_{};
    char name_[256]{};
    uint32_t sample_rate_ = 0;
    uint32_t channels_ = 0;
    uint32_t period_frames_ = 0;
    uint32_t queue_frames_ = 0;

    ComPtr<IAudioClient3> client_;
    ComPtr<IAudioRenderClient> render_;
    ComPtr<IAudioClock> clock_;
    std::vector<float> stereo_;
    UINT64 clock_frequency_ = 0;
    uint64_t written_ = 0;
    double behind_ = 0;

    std::atomic<int64_t> latency_sum_us_{0};
    std::atomic<uint32_t> latency_count_{0};
    std::atomic<uint32_t> underruns_{0};
    std::atomic<bool> is_running_{false};
    std::thread thread_;
};

ajiva_audio_device* ajiva_audio_open(ajiva_mixer* mixer, const char* name, float queue_ms, char* error, uint32_t error_bytes)
{
    try
    {
        return new ajiva_audio_device(mixer, name, queue_ms);
    }
    catch (const audio_error& e)
    {
        std::snprintf(error, error_bytes, "%s (0x%08lX)", e.what, static_cast<unsigned long>(e.result));
    }
    catch (const std::exception& e)
    {
        std::snprintf(error, error_bytes, "%s", e.what());
    }

    return nullptr;
}

void ajiva_audio_close(ajiva_audio_device* device) { delete device; }

void ajiva_audio_get_info(ajiva_audio_device* device, ajiva_audio_device_info* info) { device->get_info(*info); }
