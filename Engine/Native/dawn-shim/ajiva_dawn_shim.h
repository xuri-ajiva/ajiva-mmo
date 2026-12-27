#pragma once

#include <stdint.h>
#include <webgpu/webgpu.h>

#if defined(_WIN32)
#if defined(AJIVA_DAWN_SHIM_IMPLEMENTATION)
#define AJIVA_DAWN_EXPORT __declspec(dllexport)
#else
#define AJIVA_DAWN_EXPORT __declspec(dllimport)
#endif
#else
#define AJIVA_DAWN_EXPORT __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

// Returns an owned instance, released with wgpuInstanceRelease. Validation levels are
// 0 (Disabled), 1 (Partial), and 2 (Full); any other value returns null.
// Callback code and userdata must remain valid until the instance is released.
AJIVA_DAWN_EXPORT WGPUInstance ajivaDawnCreateInstance(const WGPUInstanceDescriptor* descriptor, int32_t validationLevel, WGPULoggingCallbackInfo loggingCallbackInfo);

#ifdef __cplusplus
}
#endif
