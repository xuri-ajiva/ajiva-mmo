#include "ajiva_dawn_shim.h"

#include <dawn/native/DawnNative.h>

WGPUInstance ajivaDawnCreateInstance(const WGPUInstanceDescriptor* descriptor, int32_t validationLevel, WGPULoggingCallbackInfo loggingCallbackInfo) {
    dawn::native::DawnInstanceDescriptor dawnDescriptor;
    switch (validationLevel) {
        case 0:
            dawnDescriptor.backendValidationLevel = dawn::native::BackendValidationLevel::Disabled;
            break;
        case 1:
            dawnDescriptor.backendValidationLevel = dawn::native::BackendValidationLevel::Partial;
            break;
        case 2:
            dawnDescriptor.backendValidationLevel = dawn::native::BackendValidationLevel::Full;
            break;
        default:
            return nullptr;
    }
    dawnDescriptor.loggingCallbackInfo = loggingCallbackInfo;

    WGPUInstanceDescriptor converted = WGPU_INSTANCE_DESCRIPTOR_INIT;
    if (descriptor) converted = *descriptor;
    // Dawn's generated C++ chain header has the C ABI layout. Keep the caller's
    // complete chain alive and unchanged while prepending the native-only extension.
    static_assert(sizeof(wgpu::ChainedStruct) == sizeof(WGPUChainedStruct));
    static_assert(alignof(wgpu::ChainedStruct) == alignof(WGPUChainedStruct));
    dawnDescriptor.nextInChain = reinterpret_cast<const wgpu::ChainedStruct*>(converted.nextInChain);
    converted.nextInChain = reinterpret_cast<WGPUChainedStruct*>(&dawnDescriptor);
    return wgpuCreateInstance(&converted);
}
