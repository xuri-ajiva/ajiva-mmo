// C API over bc7enc_rdo's block encoders (bc7enc, rgbcx) and decoders (bc7decomp, rgbcx), for the asset cooker.
//
// Every function works on `count` 4x4 blocks at once. `pixels` holds count * 16 RGBA8 texels (R first in memory),
// block after block, each block's 16 texels in row order. BC7 and BC5 blocks are 16 bytes, BC4 blocks 8 bytes.
// All functions are thread-safe; the encoder tables are built on first use.
// The C# declarations are in BcEnc.cs next to this file; change both together.
#pragma once

#include <stdint.h>

#if defined(_WIN32)
#  if defined(AJIVA_BCENC_IMPLEMENTATION)
#    define AJIVA_BCENC_API __declspec(dllexport)
#  else
#    define AJIVA_BCENC_API __declspec(dllimport)
#  endif
#else
#  define AJIVA_BCENC_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

// Bumped when a signature or the meaning of a parameter changes.
#define AJIVA_BCENC_ABI_VERSION 1
AJIVA_BCENC_API uint32_t ajiva_bcenc_abi_version(void);

// uber_level: 0 (fast) to 4 (best). perceptual != 0 weighs errors in YCbCr, for colour data; 0 for linear data.
AJIVA_BCENC_API void ajiva_bcenc_bc7(uint8_t* blocks, const uint8_t* pixels, uint32_t count, uint32_t uber_level,
    int32_t perceptual);
// Encodes the R and G channels.
AJIVA_BCENC_API void ajiva_bcenc_bc5(uint8_t* blocks, const uint8_t* pixels, uint32_t count);
// Encodes the R channel.
AJIVA_BCENC_API void ajiva_bcenc_bc4(uint8_t* blocks, const uint8_t* pixels, uint32_t count);

// Decoders write count * 16 RGBA8 texels in the same block order. BC5 fills B = 0, A = 255; BC4 fills G = B = 0,
// A = 255. Returns 0 if a BC7 block is invalid (its texels are then zero), otherwise 1.
AJIVA_BCENC_API int32_t ajiva_bcdec_bc7(uint8_t* pixels, const uint8_t* blocks, uint32_t count);
AJIVA_BCENC_API void ajiva_bcdec_bc5(uint8_t* pixels, const uint8_t* blocks, uint32_t count);
AJIVA_BCENC_API void ajiva_bcdec_bc4(uint8_t* pixels, const uint8_t* blocks, uint32_t count);

#ifdef __cplusplus
}
#endif
