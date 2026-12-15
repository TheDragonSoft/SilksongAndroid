// texopt — native ARM64 NEON texture transcoder (BC7 / DXT5 / DXT1 / RGBA32 -> ASTC).
//
// Silksong's Linux depot ships 4K/8K sprite atlases and world textures compressed
// in desktop BC7/DXT formats. Mobile GPUs (Adreno, Mali, PowerVR) have no hardware
// BC7 decoder, so Unity CPU-decompresses every atlas to uncompressed RGBA32 on load
// (expanding ~130 MB of BC7 bundles to ~1 GB of raw RGBA32 VRAM and burning 4x-9x
// GPU memory bandwidth on every frame).
//
// This library is P/Invoked by BundleSurgery during on-device content retargeting
// to transcode BC7/DXT textures into native hardware ASTC (4x4, 5x5, 6x6, 8x8)
// using bcdec + ARM astc-encoder with ARM64 NEON vectorization across all cores.
// Peak memory is kept tightly bounded (one RGBA buffer freed immediately after
// each texture) so 4 GB Android devices never hit LMK.

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <new>
#include <thread>
#include <vector>

#if defined(__unix__) || defined(__ANDROID__)
#include <unistd.h>
#endif

#if defined(__ANDROID__)
#include <android/log.h>
#define LOGE(...) __android_log_print(ANDROID_LOG_ERROR, "texopt", __VA_ARGS__)
#else
#define LOGE(...) ((void)0)
#endif

#define BCDEC_STATIC
#define BCDEC_IMPLEMENTATION
#include "third_party/bcdec/bcdec.h"

#include "third_party/astcenc/astcenc.h"

#if defined(_MSC_VER)
#define TEXOPT_EXPORT extern "C" __declspec(dllexport)
#else
#define TEXOPT_EXPORT extern "C" __attribute__((visibility("default")))
#endif

namespace {

// UnityEngine.TextureFormat IDs we accept as inputs.
constexpr int32_t kUnityFmtRGBA32 = 4;
constexpr int32_t kUnityFmtDXT1   = 10;
constexpr int32_t kUnityFmtDXT5   = 12;
constexpr int32_t kUnityFmtBC7    = 25;

unsigned int detect_threads() {
    unsigned int n = 0;
#if defined(__unix__) || defined(__ANDROID__)
    long onln = sysconf(_SC_NPROCESSORS_ONLN);
    if (onln > 0) n = static_cast<unsigned int>(onln);
#endif
    if (n == 0) n = std::thread::hardware_concurrency();
    if (n == 0) n = 4;
    return std::min<unsigned int>(n, 8u);
}

struct CachedCtx {
    int32_t bx = 0;
    int32_t by = 0;
    int32_t srgb = 0;
    int32_t quality = 0;
    unsigned int threads = 1;
    astcenc_context* ctx = nullptr;
};

std::mutex g_mutex;
std::vector<CachedCtx> g_ctx_cache;

astcenc_context* acquire_ctx(int32_t bx, int32_t by, int32_t is_srgb, int32_t quality, unsigned int threads) {
    for (const auto& c : g_ctx_cache) {
        if (c.bx == bx && c.by == by && c.srgb == is_srgb && c.quality == quality && c.threads == threads) {
            return c.ctx;
        }
    }

    const astcenc_profile profile = is_srgb ? ASTCENC_PRF_LDR_SRGB : ASTCENC_PRF_LDR;
    float preset = ASTCENC_PRE_FASTEST;
    if (quality == 1) preset = ASTCENC_PRE_FAST;
    else if (quality >= 2) preset = ASTCENC_PRE_MEDIUM;

    // Leave a_scale_radius = 0 so astcenc never allocates a second dim_x*dim_y*4
    // float buffer (134 MB on 4096x8192 textures). Per-block alpha weighting still
    // applies cleanly via ASTCENC_FLG_USE_ALPHA_WEIGHT.
    unsigned int flags = ASTCENC_FLG_USE_ALPHA_WEIGHT | ASTCENC_FLG_SELF_DECOMPRESS_ONLY;
    if (!is_srgb) {
        flags |= ASTCENC_FLG_USE_DECODE_UNORM8;
    }

    astcenc_config cfg{};
    astcenc_error err = astcenc_config_init(
        profile,
        static_cast<unsigned int>(bx),
        static_cast<unsigned int>(by),
        1u,
        preset,
        flags,
        &cfg);
    if (err != ASTCENC_SUCCESS) {
        LOGE("astcenc_config_init(%dx%d srgb=%d q=%d) failed: %s",
             bx, by, is_srgb, quality, astcenc_get_error_string(err));
        return nullptr;
    }

    astcenc_context* ctx = nullptr;
    err = astcenc_context_alloc(&cfg, threads, &ctx);
    if (err != ASTCENC_SUCCESS || !ctx) {
        LOGE("astcenc_context_alloc failed: %s", astcenc_get_error_string(err));
        return nullptr;
    }

    // Keep cache compact (in practice at most 4-6 distinct configurations exist).
    if (g_ctx_cache.size() >= 12) {
        astcenc_context_free(g_ctx_cache.front().ctx);
        g_ctx_cache.erase(g_ctx_cache.begin());
    }
    g_ctx_cache.push_back(CachedCtx{bx, by, is_srgb, quality, threads, ctx});
    return ctx;
}

size_t src_mip_bytes(int32_t fmt, int32_t w, int32_t h) {
    if (fmt == kUnityFmtRGBA32) {
        return static_cast<size_t>(w) * static_cast<size_t>(h) * 4u;
    }
    const size_t bx = static_cast<size_t>((w + 3) / 4);
    const size_t by = static_cast<size_t>((h + 3) / 4);
    const size_t block_bytes = (fmt == kUnityFmtDXT1) ? 8u : 16u;
    return bx * by * block_bytes;
}

size_t astc_mip_bytes(int32_t w, int32_t h, int32_t bx, int32_t by) {
    const size_t blocks_x = static_cast<size_t>((w + bx - 1) / bx);
    const size_t blocks_y = static_cast<size_t>((h + by - 1) / by);
    return blocks_x * blocks_y * 16u;
}

void decode_bcn_rows(
    int32_t fmt,
    const uint8_t* src,
    uint8_t* dst_rgba,
    int32_t w,
    int32_t h,
    int32_t by_start,
    int32_t by_end
) {
    const int32_t blocks_x = (w + 3) / 4;
    const size_t block_bytes = (fmt == kUnityFmtDXT1) ? 8u : 16u;
    const int32_t pitch = w * 4;
    uint8_t tile[4 * 4 * 4];

    for (int32_t by = by_start; by < by_end; ++by) {
        const int32_t py = by * 4;
        const bool full_y = (py + 4 <= h);
        const int32_t rows = full_y ? 4 : (h - py);
        const uint8_t* row_src = src + static_cast<size_t>(by) * static_cast<size_t>(blocks_x) * block_bytes;

        for (int32_t bx = 0; bx < blocks_x; ++bx) {
            const int32_t px = bx * 4;
            const uint8_t* blk = row_src + static_cast<size_t>(bx) * block_bytes;
            const bool full_x = (px + 4 <= w);

            if (full_x && full_y) {
                uint8_t* out = dst_rgba + static_cast<size_t>(py) * static_cast<size_t>(pitch) + static_cast<size_t>(px) * 4u;
                switch (fmt) {
                    case kUnityFmtBC7:  bcdec_bc7(blk, out, pitch); break;
                    case kUnityFmtDXT5: bcdec_bc3(blk, out, pitch); break;
                    case kUnityFmtDXT1: bcdec_bc1(blk, out, pitch); break;
                }
            } else {
                switch (fmt) {
                    case kUnityFmtBC7:  bcdec_bc7(blk, tile, 16); break;
                    case kUnityFmtDXT5: bcdec_bc3(blk, tile, 16); break;
                    case kUnityFmtDXT1: bcdec_bc1(blk, tile, 16); break;
                }
                const int32_t cols = full_x ? 4 : (w - px);
                for (int32_t r = 0; r < rows; ++r) {
                    uint8_t* out_row = dst_rgba + static_cast<size_t>(py + r) * static_cast<size_t>(pitch) + static_cast<size_t>(px) * 4u;
                    std::memcpy(out_row, tile + r * 16, static_cast<size_t>(cols) * 4u);
                }
            }
        }
    }
}

void decode_mip_to_rgba(
    int32_t fmt,
    const uint8_t* src,
    uint8_t* dst_rgba,
    int32_t w,
    int32_t h,
    unsigned int threads
) {
    if (fmt == kUnityFmtRGBA32) {
        std::memcpy(dst_rgba, src, static_cast<size_t>(w) * static_cast<size_t>(h) * 4u);
        return;
    }

    const int32_t blocks_x = (w + 3) / 4;
    const int32_t blocks_y = (h + 3) / 4;
    const int64_t total_blocks = static_cast<int64_t>(blocks_x) * blocks_y;

    if (threads <= 1 || blocks_y < 16 || total_blocks < 1024) {
        decode_bcn_rows(fmt, src, dst_rgba, w, h, 0, blocks_y);
        return;
    }

    const unsigned int workers = std::min<unsigned int>(threads, static_cast<unsigned int>(blocks_y));
    std::vector<std::thread> pool;
    pool.reserve(workers - 1);
    for (unsigned int t = 1; t < workers; ++t) {
        const int32_t y0 = static_cast<int32_t>((static_cast<int64_t>(blocks_y) * t) / workers);
        const int32_t y1 = static_cast<int32_t>((static_cast<int64_t>(blocks_y) * (t + 1)) / workers);
        pool.emplace_back([=]() {
            decode_bcn_rows(fmt, src, dst_rgba, w, h, y0, y1);
        });
    }
    const int32_t y1_main = static_cast<int32_t>(static_cast<int64_t>(blocks_y) / workers);
    decode_bcn_rows(fmt, src, dst_rgba, w, h, 0, y1_main);
    for (auto& th : pool) th.join();
}

// Alpha-weighted 2x box filter for optional mip generation (prevents dark fringes
// around transparent sprite/prop edges).
void downsample_2x_rgba(
    const uint8_t* src,
    int32_t sw,
    int32_t sh,
    uint8_t* dst,
    int32_t dw,
    int32_t dh
) {
    for (int32_t y = 0; y < dh; ++y) {
        const int32_t sy0 = std::min(y * 2, sh - 1);
        const int32_t sy1 = std::min(sy0 + 1, sh - 1);
        const uint8_t* r0 = src + static_cast<size_t>(sy0) * static_cast<size_t>(sw) * 4u;
        const uint8_t* r1 = src + static_cast<size_t>(sy1) * static_cast<size_t>(sw) * 4u;
        uint8_t* out = dst + static_cast<size_t>(y) * static_cast<size_t>(dw) * 4u;

        for (int32_t x = 0; x < dw; ++x) {
            const int32_t sx0 = std::min(x * 2, sw - 1);
            const int32_t sx1 = std::min(sx0 + 1, sw - 1);
            const uint8_t* p[4] = {
                r0 + sx0 * 4, r0 + sx1 * 4,
                r1 + sx0 * 4, r1 + sx1 * 4,
            };
            uint32_t a_sum = 0;
            uint32_t r_w = 0, g_w = 0, b_w = 0;
            uint32_t r_u = 0, g_u = 0, b_u = 0;
            for (int i = 0; i < 4; ++i) {
                const uint32_t a = p[i][3];
                a_sum += a;
                r_w += p[i][0] * a;
                g_w += p[i][1] * a;
                b_w += p[i][2] * a;
                r_u += p[i][0];
                g_u += p[i][1];
                b_u += p[i][2];
            }
            if (a_sum > 0) {
                out[0] = static_cast<uint8_t>((r_w + (a_sum >> 1)) / a_sum);
                out[1] = static_cast<uint8_t>((g_w + (a_sum >> 1)) / a_sum);
                out[2] = static_cast<uint8_t>((b_w + (a_sum >> 1)) / a_sum);
            } else {
                out[0] = static_cast<uint8_t>((r_u + 2u) >> 2);
                out[1] = static_cast<uint8_t>((g_u + 2u) >> 2);
                out[2] = static_cast<uint8_t>((b_u + 2u) >> 2);
            }
            out[3] = static_cast<uint8_t>((a_sum + 2u) >> 2);
            out += 4;
        }
    }
}

astcenc_error compress_mip_mt(
    astcenc_context* ctx,
    uint8_t* rgba,
    int32_t w,
    int32_t h,
    uint8_t* dst,
    size_t dst_len,
    int32_t bx,
    int32_t by,
    unsigned int threads
) {
    static constexpr astcenc_swizzle kSwizzle{
        ASTCENC_SWZ_R, ASTCENC_SWZ_G, ASTCENC_SWZ_B, ASTCENC_SWZ_A
    };

    void* slice = rgba;
    astcenc_image img{};
    img.dim_x = static_cast<unsigned int>(w);
    img.dim_y = static_cast<unsigned int>(h);
    img.dim_z = 1u;
    img.data_type = ASTCENC_TYPE_U8;
    img.data = &slice;

    const size_t nblocks = static_cast<size_t>((w + bx - 1) / bx) * static_cast<size_t>((h + by - 1) / by);
    astcenc_compress_reset(ctx);

    if (threads <= 1 || nblocks < 256) {
        astcenc_error err = astcenc_compress_image(ctx, &img, &kSwizzle, dst, dst_len, 0u);
        astcenc_compress_reset(ctx);
        return err;
    }

    std::atomic<int> first_err{static_cast<int>(ASTCENC_SUCCESS)};
    std::vector<std::thread> pool;
    pool.reserve(threads - 1);
    for (unsigned int t = 1; t < threads; ++t) {
        pool.emplace_back([&, t]() {
            astcenc_error e = astcenc_compress_image(ctx, &img, &kSwizzle, dst, dst_len, t);
            if (e != ASTCENC_SUCCESS) {
                int expected = static_cast<int>(ASTCENC_SUCCESS);
                first_err.compare_exchange_strong(expected, static_cast<int>(e));
            }
        });
    }
    astcenc_error e0 = astcenc_compress_image(ctx, &img, &kSwizzle, dst, dst_len, 0u);
    if (e0 != ASTCENC_SUCCESS) {
        int expected = static_cast<int>(ASTCENC_SUCCESS);
        first_err.compare_exchange_strong(expected, static_cast<int>(e0));
    }
    for (auto& th : pool) th.join();
    astcenc_compress_reset(ctx);
    return static_cast<astcenc_error>(first_err.load());
}

bool valid_block_size(int32_t bx, int32_t by) {
    return (bx == 4 && by == 4) ||
           (bx == 5 && by == 5) ||
           (bx == 6 && by == 6) ||
           (bx == 8 && by == 8);
}

bool valid_src_format(int32_t fmt) {
    return fmt == kUnityFmtBC7 ||
           fmt == kUnityFmtDXT5 ||
           fmt == kUnityFmtDXT1 ||
           fmt == kUnityFmtRGBA32;
}

} // namespace

TEXOPT_EXPORT int32_t texopt_version(void) {
    return 1;
}

TEXOPT_EXPORT int32_t texopt_astc_size(
    int32_t width,
    int32_t height,
    int32_t block_x,
    int32_t block_y,
    int32_t mip_count
) {
    if (width <= 0 || height <= 0 || mip_count <= 0 || !valid_block_size(block_x, block_y)) {
        return -1;
    }
    int64_t total = 0;
    int32_t w = width;
    int32_t h = height;
    for (int32_t m = 0; m < mip_count; ++m) {
        total += static_cast<int64_t>(astc_mip_bytes(w, h, block_x, block_y));
        if (total > INT32_MAX) return -1;
        w = std::max(1, w >> 1);
        h = std::max(1, h >> 1);
    }
    return static_cast<int32_t>(total);
}

TEXOPT_EXPORT int32_t texopt_transcode_to_astc(
    int32_t src_unity_fmt,
    int32_t width,
    int32_t height,
    int32_t is_srgb,
    const uint8_t* src_data,
    int32_t src_size,
    int32_t block_x,
    int32_t block_y,
    int32_t src_mips,
    int32_t gen_mips,
    int32_t quality,
    uint8_t* dst_data,
    int32_t dst_capacity,
    int32_t* out_size,
    int32_t* out_mips
) {
    if (!src_data || !dst_data || !out_size || !out_mips ||
        width <= 0 || height <= 0 || src_size <= 0 || src_mips <= 0 || dst_capacity <= 0) {
        return -1;
    }
    if (!valid_src_format(src_unity_fmt) || !valid_block_size(block_x, block_y)) {
        return -2;
    }

    const bool synthesize_mips = (src_mips == 1 && gen_mips > 1);
    int32_t target_mips = src_mips;
    if (synthesize_mips) {
        target_mips = 1;
        int32_t tw = width;
        int32_t th = height;
        while (target_mips < gen_mips && (tw > 1 || th > 1)) {
            tw = std::max(1, tw >> 1);
            th = std::max(1, th >> 1);
            if (std::min(tw, th) < 32) break;
            target_mips++;
        }
    }

    const int32_t required_dst = texopt_astc_size(width, height, block_x, block_y, target_mips);
    if (required_dst <= 0 || required_dst > dst_capacity) {
        return -4;
    }

    // Verify source buffer covers every declared source mip level before touching memory.
    {
        size_t need_src = 0;
        int32_t mw = width, mh = height;
        for (int32_t m = 0; m < src_mips; ++m) {
            need_src += src_mip_bytes(src_unity_fmt, mw, mh);
            mw = std::max(1, mw >> 1);
            mh = std::max(1, mh >> 1);
        }
        if (need_src > static_cast<size_t>(src_size)) {
            return -3;
        }
    }

    // Serialize heavy transcode work inside the process so only one large RGBA buffer
    // exists at a time while saturating all CPU cores on that single texture.
    std::lock_guard<std::mutex> lock(g_mutex);

    const unsigned int threads = detect_threads();
    astcenc_context* ctx = acquire_ctx(block_x, block_y, is_srgb ? 1 : 0, quality, threads);
    if (!ctx) {
        return -5;
    }

    std::vector<uint8_t> rgba;
    std::vector<uint8_t> next_rgba;
    try {
        rgba.resize(static_cast<size_t>(width) * static_cast<size_t>(height) * 4u);
    } catch (const std::bad_alloc&) {
        return -7;
    }

    size_t src_off = 0;
    size_t dst_off = 0;
    int32_t mw = width;
    int32_t mh = height;

    for (int32_t m = 0; m < target_mips; ++m) {
        if (m < src_mips) {
            const size_t sbytes = src_mip_bytes(src_unity_fmt, mw, mh);
            decode_mip_to_rgba(src_unity_fmt, src_data + src_off, rgba.data(), mw, mh, threads);
            src_off += sbytes;
        } else {
            // Synthesizing mip m from previous mip stored in rgba (of dims prev_w x prev_h).
            const int32_t pw = std::max(1, width >> (m - 1));
            const int32_t ph = std::max(1, height >> (m - 1));
            try {
                next_rgba.resize(static_cast<size_t>(mw) * static_cast<size_t>(mh) * 4u);
            } catch (const std::bad_alloc&) {
                return -7;
            }
            downsample_2x_rgba(rgba.data(), pw, ph, next_rgba.data(), mw, mh);
            rgba.swap(next_rgba);
        }

        const size_t dbytes = astc_mip_bytes(mw, mh, block_x, block_y);
        astcenc_error err = compress_mip_mt(
            ctx, rgba.data(), mw, mh, dst_data + dst_off, dbytes, block_x, block_y, threads);
        if (err != ASTCENC_SUCCESS) {
            LOGE("astcenc_compress_image mip %d (%dx%d) failed: %s",
                 m, mw, mh, astcenc_get_error_string(err));
            return -6;
        }
        dst_off += dbytes;

        mw = std::max(1, mw >> 1);
        mh = std::max(1, mh >> 1);
    }

    *out_size = static_cast<int32_t>(dst_off);
    *out_mips = target_mips;
    return 0;
}
