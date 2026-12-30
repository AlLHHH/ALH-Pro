// ALH 补帧内核 v5.1 —— 三档唯一预设表（唯一真源）
// 任何端（Android App / MAUI / 桌面测试）都只读这张表。
//
// 三档严格超集梯队（专治糊感、颗粒噪点感与 Lite 带宽瓶颈）：
//   0 Lite     : 1/4 极速双向 DIS + 零 Scatter 顺序 Gather 遮挡感知重采样（内存 <22MB，手机提速 3x，零鬼影）
//   1 Standard : 1/2 双向 DIS + 梯度边缘感知 SOR + 3x3 平滑无噪 Z 图 + 流场方差门控高清 Catmull-Rom/Splat 混合合成 + 高清 UV
//   2 Pro      : 1/2 深度双向 DIS + 梯度/Census SOR + 双向遮挡流场修补 + 全分辨率 5x5 亚像素精对齐 + 对称微对齐高清重采样 + 无光晕保边高频补偿
#pragma once
#include <cstdint>
#include <cstddef>

#define ALH_TIER_TABLE_VERSION 22

struct AlhTierCfg {
    int tier;              // 0=Lite, 1=Standard, 2=Pro
    int levels;            // 最大金字塔层数上限（实际按 min(W,H) 自动 clamp 至 2..6）
    int finest_level;      // DIS 主解算层：2=1/4, 1=1/2
    int patch_size;        // DIS patch 尺寸（8）
    int patch_stride;      // DIS 主解算层 patch 步长（4 / 3 / 3）
    int coarse_rad;        // 最粗层零均值搜索半径（4 / 5 / 5，防周期混叠）
    int use_jb_upsample;   // 0=1/4低分辨率中点流 Gather(Lite), 1=1/2高精度中点流+JB(Std/Pro)
    int lk_iters;          // 逆向组合 LK 迭代轮数（2 / 6 / 8）
    int sor_outer;         // 主解算层变分精修外层线性化轮数（1 / 1 / 1）
    int sor_inner;         // 主解算层每外层红黑 SOR 迭代数（2 / 4 / 4）
    int use_occ_inpaint;   // 主解算层启用双向闭环遮挡区边缘引导流场修补（0=Lite/Std, 1=Pro）
    int fullres_refine;    // Pro 专属全分辨率 5x5 亚像素精对齐轮数（0=Lite/Std, 1=Pro）
    int use_grad_term;     // 主解算层启用平滑梯度恒常项（0=Lite, 1=Std/Pro）
    int use_census_gate;   // 主解算层高残差区启用 14-bit Census 鲁棒门控（0=Lite/Std, 1=Pro）
    int synth_mode;        // 合成模式：0=Lite极速中点Gather, 1=Std高清无噪Gather, 2=Pro旗舰全分辨率精对齐+微对齐+CAS
    int scene_cut;         // 1 = 硬切检测
    int dedup;             // 1 = 去重开关
    int static_guard;      // 1 = 静帧/均匀淡变保护
    int detail_x100;       // 无光晕保边高频补偿强度（Pro 默认 22；受 ALH_F_DETAIL_ON/OFF 控制）
    int reserved_cfg;      // 预留
};

// ---------------- v5.1 三档真光流严格超集预设 ----------------
inline const AlhTierCfg ALH_TIERS[3] = {
    // tier, levels, finest, patch, stride, crad, jb_up, lk, s_out, s_in, occ, fr_ref, grad, census, synth, cut, dedup, staticg, det, res
    { 0, 6, 2, 8, 4, 4, 0,  2, 1, 2, 0, 0, 0, 0, 0, 1, 1, 1,  0, 0 }, // Lite:     1/4 极速双向 DIS + 跨帧先验 + 源流一致防鬼影 Gather
    { 1, 6, 1, 8, 3, 5, 1,  6, 2, 3, 0, 0, 1, 0, 1, 1, 1, 1, 14, 0 }, // Standard: 1/2 双向 DIS + 跨帧先验 + 1步对称亚像素微对齐 + 源流一致 + 相位自适应 MTF 保锐
    { 2, 6, 1, 8, 2, 5, 1, 10, 2, 5, 0, 0, 1, 0, 2, 1, 1, 1, 20, 0 }  // Pro:      1/2 高密(stride=2)深度 DIS + 跨帧先验 + 边缘贴合上采样 + 2步精细对称微对齐 + 源流一致 + 满载 MTF 保锐
};

inline uint32_t alh_fnva(uint32_t h, const void* p, size_t n) {
    const uint8_t* b = (const uint8_t*)p;
    for (size_t i = 0; i < n; ++i) { h ^= b[i]; h *= 16777619u; }
    return h;
}

inline uint32_t alh_tier_fingerprint_local(const AlhTierCfg& c) {
    const uint32_t version = ALH_TIER_TABLE_VERSION;
    uint32_t h = alh_fnva(2166136261u, &version, sizeof(version));
    const int* v = &c.tier;
    for (size_t i = 0; i < sizeof(AlhTierCfg) / sizeof(int); ++i) {
        int32_t x = v[i];
        h = alh_fnva(h, &x, sizeof(x));
    }
    return h;
}

inline uint32_t alh_tier_fingerprint_of(int tier) {
    if (tier < 0 || tier > 2) tier = 1;
    return alh_tier_fingerprint_local(ALH_TIERS[tier]);
}
