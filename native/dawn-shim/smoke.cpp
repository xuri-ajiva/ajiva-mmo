#include "ajiva_dawn_shim.h"

#include <cstdio>

int main() {
    WGPULoggingCallbackInfo logging = WGPU_LOGGING_CALLBACK_INFO_INIT;
    if (ajivaDawnCreateInstance(nullptr, -1, logging) != nullptr ||
        ajivaDawnCreateInstance(nullptr, 3, logging) != nullptr) {
        std::fputs("Invalid validation level accepted\n", stderr);
        return 1;
    }

    const char* enabled[] = {"allow_unsafe_apis"};
    WGPUDawnTogglesDescriptor toggles = WGPU_DAWN_TOGGLES_DESCRIPTOR_INIT;
    toggles.enabledToggleCount = 1;
    toggles.enabledToggles = enabled;
    WGPUInstanceFeatureName feature = WGPUInstanceFeatureName_TimedWaitAny;
    WGPUInstanceDescriptor descriptor = WGPU_INSTANCE_DESCRIPTOR_INIT;
    descriptor.nextInChain = &toggles.chain;
    descriptor.requiredFeatureCount = 1;
    descriptor.requiredFeatures = &feature;

    for (int32_t level = 0; level <= 2; ++level) {
        WGPUInstance instance = ajivaDawnCreateInstance(&descriptor, level, logging);
        if (!instance) {
            std::fprintf(stderr, "Instance creation failed at validation level %d\n", level);
            return 1;
        }
        wgpuInstanceRelease(instance);
        if (descriptor.nextInChain != &toggles.chain || toggles.chain.next != nullptr ||
            toggles.enabledToggleCount != 1 || toggles.enabledToggles != enabled) {
            std::fputs("Caller descriptor chain modified\n", stderr);
            return 1;
        }
    }

    WGPUInstance instance = ajivaDawnCreateInstance(nullptr, 0, logging);
    if (!instance) return 1;
    wgpuInstanceRelease(instance);
    std::puts("Dawn shim smoke checks passed");
}
