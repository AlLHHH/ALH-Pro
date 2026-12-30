// ALH 补帧内核 —— 稳定 C ABI（v2 + v1 兼容）
//
// 设计目标：
//  - 调用方（Android App / MAUI / 测试程序）只依赖这个头，不碰 C++ 类型。
//  - v2 是 ctx 模型：一个 ctx 只能单线程使用；多路并发 = 每路一个 ctx。
//  - v1 的 5 个旧符号（alh_interp_pair / alh_set_tier / alh_set_threads /
//    alh_reset / alh_build_tag）原样保留，语义不变（进程级默认 ctx）。
#pragma once
#include <stddef.h>
#include <stdint.h>

#define ALH_ABI_VERSION 2

#ifndef ALH_EXPORT
#  if defined(_WIN32)
#    define ALH_EXPORT __declspec(dllexport)
#  else
#    define ALH_EXPORT __attribute__((visibility("default")))
#  endif
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef enum {
    ALH_TIER_LITE = 0,
    ALH_TIER_STANDARD = 1,
    ALH_TIER_PRO = 2
} AlhTier;

// flags：默认值来自档位表；这里只做“强制开/强制关”的覆盖。
enum {
    ALH_F_DEDUP_ON     = 1 << 0,
    ALH_F_DEDUP_OFF    = 1 << 1,
    ALH_F_SCENE_ON     = 1 << 2,
    ALH_F_SCENE_OFF    = 1 << 3,
    ALH_F_DETAIL_ON    = 1 << 4,
    ALH_F_DETAIL_OFF   = 1 << 5,
    ALH_F_PROGRESS_LOG = 1 << 6   // 库模式下发进度日志（默认关）
};

typedef struct {
    int   abi_version;      // 必须 = ALH_ABI_VERSION
    int   struct_size;      // 必须 = sizeof(AlhConfig)
    int   tier;             // AlhTier
    int   width;            // 偶数（YUV420p）
    int   height;           // 偶数
    int   threads;          // 0 = auto（默认 min(8, cores-1)）
    int   flags;            // ALH_F_*
    float scene_cut_thr;    // <=0 自动（默认 26 灰阶）
    float dedup_thr;        // <0 按首帧噪声自适应
    int   reserved[6];      // 必须清零
} AlhConfig;

typedef struct {
    double ms_match;
    double ms_flow;
    double ms_synth;
    double ms_total;
    int    pairs;
    int    frames_out;
    int    dup_frames;
    int    cut_frames;
    unsigned long long peak_bytes;
} AlhStats;

typedef struct AlhCtx AlhCtx;

ALH_EXPORT AlhCtx* alh_create(const AlhConfig* cfg);
ALH_EXPORT int     alh_reconfigure(AlhCtx* ctx, const AlhConfig* cfg);
ALH_EXPORT void    alh_reset_sequence(AlhCtx* ctx);   // 换片：清时域/噪声标定
ALH_EXPORT void    alh_destroy(AlhCtx* ctx);

// 生成 n_out 张中间帧（t = (i+1)/(n_out+1)；times 非 NULL 时用 times[i]）。
// 输出为 n_out 张连续 YUV420p（每张 w*h*3/2 字节）。out_cap 是输出缓冲的“字节数”。
// 返回写出帧数，<0 为错误码（ALH_ERR_CAP 表示 out_cap 不够，ALH_ERR_DIM 表示尺寸非法）。
ALH_EXPORT int alh_interp_planes(AlhCtx* ctx,
                                 const uint8_t* y0, const uint8_t* u0, const uint8_t* v0,
                                 const uint8_t* y1, const uint8_t* u1, const uint8_t* v1,
                                 int n_out, const float* times,
                                 uint8_t* out, size_t out_cap);

ALH_EXPORT const AlhStats* alh_stats(const AlhCtx* ctx);
ALH_EXPORT uint32_t        alh_tier_fingerprint(int tier);
ALH_EXPORT const char*     alh_build_tag(void);

// ---------------- v1 兼容（进程级默认 ctx） ----------------
// 语义与旧版一致：输入两帧、输出 nframes-1 张均匀相位中间帧。
// 注意：out_cap 是“最多输出帧数”（旧 ABI 语义，不是字节数！），调用方
// （手机版 AlhFlowService.cs）按 OutCapBytes/每帧字节数 算好帧数后传入。
// 实际输出 = min(nframes-1, out_cap) 张；W/H 必须为偶数且 <= 16384。
ALH_EXPORT int  alh_interp_pair(const uint8_t* f0, const uint8_t* f1,
                                int w, int h, int nframes,
                                uint8_t* out, int out_cap);
ALH_EXPORT void alh_set_tier(int tier);
ALH_EXPORT void alh_set_threads(int n);
// v1 进程级 flags（ALH_F_* 位掩码）：默认 0 表示沿用档位预设；
// 传 ALH_F_DEDUP_OFF 可显式关闭判重（与 alh_set_tier/threads 一样跨
// alh_reset 保留，直到再次调用或传 0）。ALH_F_DEDUP_OFF 优先于 ON。
ALH_EXPORT void alh_set_flags(int flags);
ALH_EXPORT void alh_reset(void);

// 错误码
enum {
    ALH_OK            = 0,
    ALH_ERR_ARG       = -1,
    ALH_ERR_ABI       = -2,
    ALH_ERR_OOM       = -3,
    ALH_ERR_CAP       = -4,
    ALH_ERR_INTERNAL  = -5,
    ALH_ERR_DIM       = -6
};

#ifdef __cplusplus
}
#endif
