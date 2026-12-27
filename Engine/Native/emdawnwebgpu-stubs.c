// Native-Dawn-only entry points that WebGPUSharp binds but emdawnwebgpu does not implement. WebGPUSharp never calls
// them in the browser (OperatingSystem.IsBrowser() guards), but the wasm SDK's pinvoke table references every
// [DllImport("webgpu_dawn")], so the link needs a definition. Reaching one is a bug, so each traps with its name.

#include <emscripten/emscripten.h>
#include <webgpu/webgpu.h>

// Native Dawn passes these structs by value. The wasm32 C ABI passes any struct with more than one field as a
// pointer, so this stand-in gives the stubs the same wasm signatures without native Dawn's header.
typedef struct NativeDawnStruct {
    void* fields[2];
} NativeDawnStruct;

#define AJIVA_BROWSER_UNSUPPORTED(name) \
    emscripten_run_script("console.error('" name " is native Dawn only and must not be called in the browser')"); \
    __builtin_trap()

WGPUStatus wgpuAdapterGetFormatCapabilities(WGPUAdapter adapter, WGPUTextureFormat format, void* capabilities) {
    AJIVA_BROWSER_UNSUPPORTED("wgpuAdapterGetFormatCapabilities");
}

void wgpuAdapterPropertiesMemoryHeapsFreeMembers(NativeDawnStruct value) {
    AJIVA_BROWSER_UNSUPPORTED("wgpuAdapterPropertiesMemoryHeapsFreeMembers");
}

void wgpuDawnDrmFormatCapabilitiesFreeMembers(NativeDawnStruct value) {
    AJIVA_BROWSER_UNSUPPORTED("wgpuDawnDrmFormatCapabilitiesFreeMembers");
}

void wgpuDeviceSetLoggingCallback(WGPUDevice device, NativeDawnStruct callbackInfo) {
    AJIVA_BROWSER_UNSUPPORTED("wgpuDeviceSetLoggingCallback");
}
