// ALH 补帧内核 —— 内部 C++ 接口（不对外；对外只用 alh_api.h）
#pragma once
#include "alh_api.h"
#include "alh_tiers.h"
#include <stddef.h>

namespace alh {

struct Engine;

Engine* create(const AlhConfig* cfg);
void    destroy(Engine* e);
int     reconfigure(Engine* e, const AlhConfig* cfg);
int     set_tier_config(Engine* e, const AlhTierCfg& cfg);
void    set_verbose(Engine* e, bool on);
void    reset(Engine* e);
int     interp(Engine* e,
               const uint8_t* y0, const uint8_t* u0, const uint8_t* v0,
               const uint8_t* y1, const uint8_t* u1, const uint8_t* v1,
               int n_out, const float* times,
               uint8_t* out, size_t out_cap);
// 判定两帧是否为噪声/编码级的重复帧（供 CLI Span-based 动漫去重重定时使用）
bool    is_dup_pair(Engine* e,
                    const uint8_t* y0, const uint8_t* u0, const uint8_t* v0,
                    const uint8_t* y1, const uint8_t* u1, const uint8_t* v1);
const AlhStats* stats(const Engine* e);
int     threads(const Engine* e);
uint32_t fingerprint(int tier);
const char* build_tag();

} // namespace alh

// CLI 入口（库模式下也存在，但不会被执行）
extern "C" int alh_cli_main(int argc, char** argv);
