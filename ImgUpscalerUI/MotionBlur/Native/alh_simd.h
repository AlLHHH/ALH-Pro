// ALH 补帧内核 —— SIMD 基础原语（ARM NEON / x86 SSE2 / 标量参考）
//
// 所有原语保证与标量路径逐字节/逐位完全一致（整数精确运算），
// 满足 ALH_SCALAR=1 与 SIMD 零差异的跨平台确定性铁律。
#pragma once
#include <stdint.h>
#include <stddef.h>

#if defined(__ARM_NEON)
#  include <arm_neon.h>
#elif defined(__SSE2__)
#  include <emmintrin.h>
#endif

// 1 = 强制标量路径（自检/一致性对比用；由 ALH_SCALAR=1 设置）
extern int alh_simd_force_scalar;

// 两个矩形块（w×h，行跨度 astep/bstep）的绝对差之和。
static inline int alh_sad_rect(const uint8_t* a, int astep,
                               const uint8_t* b, int bstep, int w, int h) {
#if defined(__ARM_NEON)
    if (!alh_simd_force_scalar) {
        uint32x4_t acc = vdupq_n_u32(0);
        int tail = 0;
        for (int y = 0; y < h; ++y) {
            const uint8_t* pa = a + (size_t)y * astep;
            const uint8_t* pb = b + (size_t)y * bstep;
            int x = 0;
            for (; x + 16 <= w; x += 16) {
                uint8x16_t va = vld1q_u8(pa + x);
                uint8x16_t vb = vld1q_u8(pb + x);
                uint16x8_t d = vpadalq_u8(vdupq_n_u16(0), vabdq_u8(va, vb));
                acc = vaddw_u16(acc, vget_low_u16(d));
                acc = vaddw_u16(acc, vget_high_u16(d));
            }
            for (; x < w; ++x) tail += (pa[x] > pb[x]) ? (pa[x] - pb[x]) : (pb[x] - pa[x]);
        }
        uint32x2_t p = vadd_u32(vget_low_u32(acc), vget_high_u32(acc));
        p = vpadd_u32(p, p);
        return (int)vget_lane_u32(p, 0) + tail;
    }
#elif defined(__SSE2__)
    if (!alh_simd_force_scalar) {
        __m128i acc = _mm_setzero_si128();
        for (int y = 0; y < h; ++y) {
            const uint8_t* pa = a + (size_t)y * astep;
            const uint8_t* pb = b + (size_t)y * bstep;
            int x = 0;
            for (; x + 16 <= w; x += 16) {
                __m128i va = _mm_loadu_si128((const __m128i*)(pa + x));
                __m128i vb = _mm_loadu_si128((const __m128i*)(pb + x));
                acc = _mm_add_epi64(acc, _mm_sad_epu8(va, vb));
            }
            for (; x < w; ++x) {
                int d = (int)pa[x] - (int)pb[x];
                acc = _mm_add_epi64(acc, _mm_cvtsi32_si128(d < 0 ? -d : d));
            }
        }
        int64_t q[2];
        _mm_storeu_si128((__m128i*)q, acc);
        return (int)(q[0] + q[1]);
    }
#endif
    int s = 0;
    for (int y = 0; y < h; ++y) {
        const uint8_t* pa = a + (size_t)y * astep;
        const uint8_t* pb = b + (size_t)y * bstep;
        for (int x = 0; x < w; ++x) {
            int d = (int)pa[x] - (int)pb[x];
            s += d < 0 ? -d : d;
        }
    }
    return s;
}

// 8x8 块的零均值绝对差之和（精确均值扣除）+ 返回块均值差 |sumA - sumB|。
// 用于 DIS 粗层搜索与传播，NEON / SSE2 / 标量结果逐位完全一致。
static inline int alh_zmsad_8x8(const uint8_t* a, int astep,
                                const uint8_t* b, int bstep,
                                int& mean_abs_diff) {
#if defined(__ARM_NEON)
    if (!alh_simd_force_scalar) {
        uint16x8_t sa = vdupq_n_u16(0), sb = vdupq_n_u16(0);
        uint8x8_t ra[8], rb[8];
        for (int y = 0; y < 8; ++y) {
            ra[y] = vld1_u8(a + (size_t)y * astep);
            rb[y] = vld1_u8(b + (size_t)y * bstep);
            sa = vaddw_u8(sa, ra[y]);
            sb = vaddw_u8(sb, rb[y]);
        }
        int sumA = (int)(vgetq_lane_u16(sa,0)+vgetq_lane_u16(sa,1)+vgetq_lane_u16(sa,2)+vgetq_lane_u16(sa,3)+
                         vgetq_lane_u16(sa,4)+vgetq_lane_u16(sa,5)+vgetq_lane_u16(sa,6)+vgetq_lane_u16(sa,7));
        int sumB = (int)(vgetq_lane_u16(sb,0)+vgetq_lane_u16(sb,1)+vgetq_lane_u16(sb,2)+vgetq_lane_u16(sb,3)+
                         vgetq_lane_u16(sb,4)+vgetq_lane_u16(sb,5)+vgetq_lane_u16(sb,6)+vgetq_lane_u16(sb,7));
        int dmean = (sumA - sumB + (sumA >= sumB ? 32 : -32)) / 64;
        mean_abs_diff = sumA >= sumB ? (sumA - sumB) : (sumB - sumA);
        int16x8_t dm = vdupq_n_s16((int16_t)dmean);
        int32x4_t acc = vdupq_n_s32(0);
        for (int y = 0; y < 8; ++y) {
            int16x8_t da = vreinterpretq_s16_u16(vmovl_u8(ra[y]));
            int16x8_t db = vreinterpretq_s16_u16(vmovl_u8(rb[y]));
            int16x8_t df = vabdq_s16(vsubq_s16(da, db), dm);
            acc = vaddw_s16(acc, vget_low_s16(df));
            acc = vaddw_s16(acc, vget_high_s16(df));
        }
        return (int)(vgetq_lane_s32(acc,0)+vgetq_lane_s32(acc,1)+vgetq_lane_s32(acc,2)+vgetq_lane_s32(acc,3));
    }
#elif defined(__SSE2__)
    if (!alh_simd_force_scalar) {
        __m128i zero = _mm_setzero_si128();
        __m128i sa = zero, sb = zero;
        __m128i ra[8], rb[8];
        for (int y = 0; y < 8; ++y) {
            ra[y] = _mm_unpacklo_epi8(_mm_loadl_epi64((const __m128i*)(a + (size_t)y * astep)), zero);
            rb[y] = _mm_unpacklo_epi8(_mm_loadl_epi64((const __m128i*)(b + (size_t)y * bstep)), zero);
            sa = _mm_add_epi16(sa, ra[y]);
            sb = _mm_add_epi16(sb, rb[y]);
        }
        int16_t qa[8], qb[8];
        _mm_storeu_si128((__m128i*)qa, sa);
        _mm_storeu_si128((__m128i*)qb, sb);
        int sumA = qa[0]+qa[1]+qa[2]+qa[3]+qa[4]+qa[5]+qa[6]+qa[7];
        int sumB = qb[0]+qb[1]+qb[2]+qb[3]+qb[4]+qb[5]+qb[6]+qb[7];
        int dmean = (sumA - sumB + (sumA >= sumB ? 32 : -32)) / 64;
        mean_abs_diff = sumA >= sumB ? (sumA - sumB) : (sumB - sumA);
        __m128i dm = _mm_set1_epi16((short)dmean);
        __m128i acc = zero;
        for (int y = 0; y < 8; ++y) {
            __m128i diff = _mm_sub_epi16(_mm_sub_epi16(ra[y], rb[y]), dm);
            __m128i mask = _mm_srai_epi16(diff, 15);
            __m128i ad = _mm_sub_epi16(_mm_xor_si128(diff, mask), mask);
            acc = _mm_add_epi16(acc, ad);
        }
        int16_t qd[8];
        _mm_storeu_si128((__m128i*)qd, acc);
        return qd[0]+qd[1]+qd[2]+qd[3]+qd[4]+qd[5]+qd[6]+qd[7];
    }
#endif
    int sumA = 0, sumB = 0;
    for (int y = 0; y < 8; ++y) {
        const uint8_t* pa = a + (size_t)y * astep;
        const uint8_t* pb = b + (size_t)y * bstep;
        for (int x = 0; x < 8; ++x) { sumA += pa[x]; sumB += pb[x]; }
    }
    int dmean = (sumA - sumB + (sumA >= sumB ? 32 : -32)) / 64;
    mean_abs_diff = sumA >= sumB ? (sumA - sumB) : (sumB - sumA);
    int zmsad = 0;
    for (int y = 0; y < 8; ++y) {
        const uint8_t* pa = a + (size_t)y * astep;
        const uint8_t* pb = b + (size_t)y * bstep;
        for (int x = 0; x < 8; ++x) {
            int d = ((int)pa[x] - (int)pb[x]) - dmean;
            zmsad += d < 0 ? -d : d;
        }
    }
    return zmsad;
}
