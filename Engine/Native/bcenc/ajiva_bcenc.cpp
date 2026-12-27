#include "ajiva_bcenc.h"

#include <bc7decomp.h>
#include <bc7enc.h>
#include <rgbcx.h>

#include <cstring>
#include <mutex>

namespace
{
constexpr uint32_t PixelsPerBlock = 16 * 4;

void EnsureInitialized()
{
    static std::once_flag once;
    std::call_once(once, [] {
        bc7enc_compress_block_init();
        rgbcx::init();
    });
}
} // namespace

extern "C" {

uint32_t ajiva_bcenc_abi_version(void) { return AJIVA_BCENC_ABI_VERSION; }

void ajiva_bcenc_bc7(uint8_t* blocks, const uint8_t* pixels, uint32_t count, uint32_t uber_level, int32_t perceptual)
{
    EnsureInitialized();
    bc7enc_compress_block_params params;
    bc7enc_compress_block_params_init(&params);
    params.m_uber_level = uber_level > BC7ENC_MAX_UBER_LEVEL ? BC7ENC_MAX_UBER_LEVEL : uber_level;
    if (!perceptual) bc7enc_compress_block_params_init_linear_weights(&params);

    for (uint32_t i = 0; i < count; i++)
        bc7enc_compress_block(blocks + i * 16, pixels + i * PixelsPerBlock, &params);
}

void ajiva_bcenc_bc5(uint8_t* blocks, const uint8_t* pixels, uint32_t count)
{
    EnsureInitialized();
    for (uint32_t i = 0; i < count; i++)
        rgbcx::encode_bc5_hq(blocks + i * 16, pixels + i * PixelsPerBlock);
}

void ajiva_bcenc_bc4(uint8_t* blocks, const uint8_t* pixels, uint32_t count)
{
    EnsureInitialized();
    for (uint32_t i = 0; i < count; i++)
        rgbcx::encode_bc4_hq(blocks + i * 8, pixels + i * PixelsPerBlock);
}

int32_t ajiva_bcdec_bc7(uint8_t* pixels, const uint8_t* blocks, uint32_t count)
{
    int32_t valid = 1;
    for (uint32_t i = 0; i < count; i++)
    {
        auto* out = reinterpret_cast<bc7decomp::color_rgba*>(pixels + i * PixelsPerBlock);
        if (!bc7decomp::unpack_bc7(blocks + i * 16, out))
        {
            memset(out, 0, PixelsPerBlock);
            valid = 0;
        }
    }
    return valid;
}

void ajiva_bcdec_bc5(uint8_t* pixels, const uint8_t* blocks, uint32_t count)
{
    for (uint32_t i = 0; i < count; i++)
    {
        uint8_t* out = pixels + i * PixelsPerBlock;
        for (uint32_t t = 0; t < 16; t++)
        {
            out[t * 4 + 2] = 0;
            out[t * 4 + 3] = 255;
        }
        rgbcx::unpack_bc5(blocks + i * 16, out);
    }
}

void ajiva_bcdec_bc4(uint8_t* pixels, const uint8_t* blocks, uint32_t count)
{
    for (uint32_t i = 0; i < count; i++)
    {
        uint8_t* out = pixels + i * PixelsPerBlock;
        for (uint32_t t = 0; t < 16; t++)
        {
            out[t * 4 + 1] = 0;
            out[t * 4 + 2] = 0;
            out[t * 4 + 3] = 255;
        }
        rgbcx::unpack_bc4(blocks + i * 8, out);
    }
}

} // extern "C"
