// ALH 补帧内核 —— C ABI 薄封装（v2 + v1 兼容）
//
// 编译：
//   clang++ -shared -fPIC -O3 -std=c++17 -DALH_EMBEDDED alhift.cpp alhift_lib.cpp
// 说明：
//   - v2：多 ctx，每 ctx 独立时域/缓冲；同一 ctx 不要并发调用。
//   - v1：进程级默认 ctx；语义与旧版完全一致（输入两帧、输出 nframes-1 张）。
#include "alh_api.h"
#include "alh_engine.h"

#include <atomic>
#include <mutex>

namespace {

std::mutex g_mu;
alh::Engine* g_ctx = nullptr;
std::atomic<int> g_tier{1};
std::atomic<int> g_threads{0};
std::atomic<int> g_flags{0};

AlhConfig make_cfg(int w, int h, int tier, int threads) {
    AlhConfig c{};
    c.abi_version = ALH_ABI_VERSION;
    c.struct_size = (int)sizeof(AlhConfig);
    c.tier = tier;
    c.width = w;
    c.height = h;
    c.threads = threads;
    c.flags = g_flags.load(std::memory_order_relaxed);
    return c;
}

inline alh::Engine* eng(AlhCtx* c) { return reinterpret_cast<alh::Engine*>(c); }
inline const alh::Engine* eng(const AlhCtx* c) { return reinterpret_cast<const alh::Engine*>(c); }

} // namespace

extern "C" {

// C 调用方不能接收 C++ 异常。沿用原有的空指针和 ALH_ERR_INTERNAL 失败约定。
AlhCtx* alh_create(const AlhConfig* cfg) try {
    return reinterpret_cast<AlhCtx*>(alh::create(cfg));
} catch (...) {
    return nullptr;
}

int alh_reconfigure(AlhCtx* ctx, const AlhConfig* cfg) try {
    return alh::reconfigure(eng(ctx), cfg);
} catch (...) {
    return ALH_ERR_INTERNAL;
}

void alh_reset_sequence(AlhCtx* ctx) try {
    if (ctx) alh::reset(eng(ctx));
} catch (...) {
    // 旧的 void 签名没有错误返回通道。
}

void alh_destroy(AlhCtx* ctx) try {
    alh::destroy(eng(ctx));
} catch (...) {
    // SafeHandle 释放路径不得向托管调用方抛异常。
}

int alh_interp_planes(AlhCtx* ctx,
                      const uint8_t* y0, const uint8_t* u0, const uint8_t* v0,
                      const uint8_t* y1, const uint8_t* u1, const uint8_t* v1,
                      int n_out, const float* times,
                      uint8_t* out, size_t out_cap) try {
    return alh::interp(eng(ctx), y0, u0, v0, y1, u1, v1, n_out, times, out, out_cap);
} catch (...) {
    return ALH_ERR_INTERNAL;
}

const AlhStats* alh_stats(const AlhCtx* ctx) try {
    return ctx ? alh::stats(eng(ctx)) : nullptr;
} catch (...) {
    return nullptr;
}

uint32_t alh_tier_fingerprint(int tier) try {
    return alh::fingerprint(tier);
} catch (...) {
    return 0;
}

const char* alh_build_tag(void) try {
    return alh::build_tag();
} catch (...) {
    return nullptr;
}

// ---------------- v1 兼容 ----------------
int alh_interp_pair(const uint8_t* f0, const uint8_t* f1,
                    int w, int h, int nframes,
                    uint8_t* out, int out_cap) try {
    if (!f0 || !f1 || !out || w <= 0 || h <= 0 || nframes < 2) return ALH_ERR_ARG;
    if ((w & 1) || (h & 1)) return ALH_ERR_DIM;
    // 与内核 reconfigure 的尺寸上限保持一致（见 alhift.cpp ALH_MAX_DIM/ALH_MAX_PIXELS）；
    // 首次调用就拒绝，避免 create 失败被笼统报成 ALH_ERR_INTERNAL。
    if (w > 16384 || h > 16384 || (long long)w * h > (64LL << 20)) return ALH_ERR_DIM;
    if (out_cap < 0) return ALH_ERR_CAP;
    std::lock_guard<std::mutex> lk(g_mu);
    AlhConfig cfg = make_cfg(w, h, g_tier.load(std::memory_order_relaxed),
                             g_threads.load(std::memory_order_relaxed));
    if (!g_ctx) {
        g_ctx = alh::create(&cfg);
        if (!g_ctx) return ALH_ERR_INTERNAL;
    } else {
        int rc = alh::reconfigure(g_ctx, &cfg);
        if (rc != ALH_OK) return rc;
    }
    const size_t ysz = (size_t)w * h, csz = (size_t)(w / 2) * (h / 2);
    const size_t fsz = ysz + 2 * csz;
    const uint8_t* u0 = f0 + ysz; const uint8_t* v0 = u0 + csz;
    const uint8_t* u1 = f1 + ysz; const uint8_t* v1 = u1 + csz;
    // 旧 ABI 契约（必须与手机版 AlhFlowService.cs 一致）：
    //   out_cap = 输出缓冲能容纳的“帧数”，不是字节数。
    //   旧内核就是 if (g_outCount >= g_outCap) return; 因此这里按帧数截断，
    //   再换算成字节数交给 v2 内核。传 0 表示一帧也不出（返回 0）。
    int n = nframes - 1;
    if (n > out_cap) n = out_cap;
    if (n <= 0) return 0;
    if ((size_t)n > SIZE_MAX / fsz) return ALH_ERR_CAP;
    return alh::interp(g_ctx, f0, u0, v0, f1, u1, v1, n, nullptr, out, fsz * (size_t)n);
} catch (...) {
    return ALH_ERR_INTERNAL;
}

void alh_set_tier(int tier) {
    g_tier.store(tier < 0 ? 0 : (tier > 2 ? 2 : tier), std::memory_order_relaxed);
}

void alh_set_threads(int n) {
    g_threads.store(n < 0 ? 0 : n, std::memory_order_relaxed);
}

// v1: process-wide flag overrides for the default context (same ALH_F_* bits
// as AlhConfig.flags; ALH_F_DEDUP_OFF disables dedup for subsequent pairs).
void alh_set_flags(int flags) {
    g_flags.store(flags, std::memory_order_relaxed);
}

void alh_reset(void) try {
    std::lock_guard<std::mutex> lk(g_mu);
    if (g_ctx) alh::reset(g_ctx);
} catch (...) {
    // 包括获取旧接口的进程级互斥锁时发生的异常。
}

} // extern "C"
