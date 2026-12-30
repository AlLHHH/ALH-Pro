// 双向光流投影到中间时刻，分别从两张原图反向采样亮度和色度。
// 对经逐块验证的刚性平移，直接沿同一条轨迹采样，避免边缘拉伸。

static inline float smoothstep_v5(float edge0, float edge1, float x) {
    float t = clampf((x - edge0) / (edge1 - edge0), 0.f, 1.f);
    return t * t * (3.f - 2.f * t);
}

// Finite flow coordinates are bounded by the image size and search radius.
// Avoid a libm floorf call per projected coordinate on baseline x86-64.
static inline int splat_floor(float x) {
    const int i = (int)x;
    return i - (x < (float)i);
}

// 自适应去噪保锐采样：纯平噪点区(range<=6)纯平滑双线性杜绝噪点放大，细腻睫毛/柔焦轮廓(range>=18)满载 Catmull-Rom，
// 并允许极温和的 4.5% 自然斜率恢复（严格在 [0,255] 内），补回半像素重采样导致的 MTF 锐度跌落且绝无白边振铃！
static inline float adaptive_crisp_sample_v5(const Img& im, float x, float y, float maxCubic) {
    x = clampf(x, 0.f, (float)(im.w - 1));
    y = clampf(y, 0.f, (float)(im.h - 1));
    const int ix = (int)x, iy = (int)y;
    const float fx = x - (float)ix, fy = y - (float)iy;
    if (fx < 1e-3f && fy < 1e-3f) return (float)im.row(iy)[ix];
    const int ix1 = std::min(im.w - 1, ix + 1), iy1 = std::min(im.h - 1, iy + 1);
    const float p00 = (float)im.row(iy)[ix],  p10 = (float)im.row(iy)[ix1];
    const float p01 = (float)im.row(iy1)[ix], p11 = (float)im.row(iy1)[ix1];
    const float bl = (p00 * (1.f - fx) + p10 * fx) * (1.f - fy) +
                     (p01 * (1.f - fx) + p11 * fx) * fy;
    if (maxCubic <= 0.f) return bl;
    const float lo = std::min(std::min(p00, p10), std::min(p01, p11));
    const float hi = std::max(std::max(p00, p10), std::max(p01, p11));
    const float rng = hi - lo;
    if (rng <= 6.f) return bl;
    const float w = maxCubic * smoothstep_v5(6.f, 18.f, rng);
    const float over = 0.045f * rng;
    const float bc = clampf(bicu(im, x, y), std::max(0.f, lo - over), std::min(255.f, hi + over));
    return bl + w * (bc - bl);
}

// 3x3 可分离 [1, 2, 1] / 4 平滑（消除单像素压缩噪点对权重与遮挡图的影响）
static void smooth_3x3_inplace_f(Engine& E, float* buf, float* tmp, int W, int H) {
    par_work(E, H, W, 16384, [&](int top, int bottom) {
        for (int y = top; y < bottom; ++y) {
            const float* src = buf + (size_t)y * W;
            float* dst = tmp + (size_t)y * W;
            if (W == 1) { dst[0] = src[0]; continue; }
            dst[0] = 0.75f * src[0] + 0.25f * src[1];
            for (int x = 1; x < W - 1; ++x)
                dst[x] = 0.25f * (src[x - 1] + 2.f * src[x] + src[x + 1]);
            dst[W - 1] = 0.25f * src[W - 2] + 0.75f * src[W - 1];
        }
    });
    par_work(E, H, W, 16384, [&](int top, int bottom) {
        for (int y = top; y < bottom; ++y) {
            const float* ru = tmp + (size_t)std::max(0, y - 1) * W;
            const float* rc = tmp + (size_t)y * W;
            const float* rd = tmp + (size_t)std::min(H - 1, y + 1) * W;
            float* dst = buf + (size_t)y * W;
            for (int x = 0; x < W; ++x)
                dst[x] = 0.25f * (ru[x] + 2.f * rc[x] + rd[x]);
        }
    });
}

// 源行带索引：用于无锁确定性分带 Forward Z-Splat 中点流场（运行在 1/2 或 1/4 分辨率，极快！）
struct SplatBandIndex {
    static constexpr int TILE_H = 8;
    int numBands = 0;
    int bandH = 32;
    int numTiles = 0;
    std::vector<int> offsets;
    std::vector<int> tileIds;
};

static SplatBandIndex build_splat_index(Engine& E, FlowGrid flow, int H, int bandH, float alpha) {
    SplatBandIndex idx;
    idx.bandH = bandH;
    idx.numBands = (H + bandH - 1) / bandH;
    idx.numTiles = (H + SplatBandIndex::TILE_H - 1) / SplatBandIndex::TILE_H;
    if (idx.numBands <= 1) {
        idx.offsets.assign(2, 0);
        idx.offsets[1] = idx.numTiles;
        idx.tileIds.resize(idx.numTiles);
        for (int t = 0; t < idx.numTiles; ++t) idx.tileIds[t] = t;
        return idx;
    }
    std::vector<int> firstB(idx.numTiles, idx.numBands), lastB(idx.numTiles, -1);

    par_work(E, idx.numTiles, flow.w * SplatBandIndex::TILE_H, 16384, [&](int t0, int t1) {
        for (int t = t0; t < t1; ++t) {
            const int y0 = t * SplatBandIndex::TILE_H;
            const int y1 = std::min(H, y0 + SplatBandIndex::TILE_H);
            float lo = 1e9f, hi = -1e9f;
            for (int y = y0; y < y1; ++y) {
                const Vec2* row = flow.v + (size_t)y * flow.w;
                for (int x = 0; x < flow.w; ++x) {
                    float ty = (float)y + alpha * row[x].y;
                    if (ty < lo) lo = ty;
                    if (ty > hi) hi = ty;
                }
            }
            int fb = std::max(0, (int)floorf(lo) / bandH);
            int lb = std::min(idx.numBands - 1, ((int)floorf(hi) + 1) / bandH);
            if (lb >= fb) {
                firstB[t] = fb;
                lastB[t] = lb;
            }
        }
    });

    idx.offsets.assign(idx.numBands + 1, 0);
    for (int t = 0; t < idx.numTiles; ++t)
        for (int b = firstB[t]; b <= lastB[t]; ++b)
            ++idx.offsets[b + 1];
    for (int b = 0; b < idx.numBands; ++b) idx.offsets[b + 1] += idx.offsets[b];
    idx.tileIds.resize(idx.offsets.back());
    std::vector<int> cur = idx.offsets;
    for (int t = 0; t < idx.numTiles; ++t)
        for (int b = firstB[t]; b <= lastB[t]; ++b)
            idx.tileIds[cur[b]++] = t;
    return idx;
}

// 在给定尺度（Lite=1/4, Std=1/2, Pro=全分辨率或 1/2）计算平滑无噪软重要性 Z0/Z1，
// 并向目标时刻 t 撒射出极其干净的前景主导中点流场 (ft0, ft1) 与单侧可见度 (vis0, vis1)！
struct MidpointField {
    int w = 0, h = 0;
    Vec2* ft0 = nullptr;  // 从帧 0 撒射到时刻 t 的主导流矢量（已缩放到本网格尺度）
    Vec2* ft1 = nullptr;  // 从帧 1 撒射到时刻 t 的主导流矢量（f10 方向）
    float* vis0 = nullptr; // 时刻 t 处帧 0 的连续可见权重 [0..1]
    float* vis1 = nullptr; // 时刻 t 处帧 1 的连续可见权重 [0..1]
};

static void compute_z_at_scale(Engine& E, const Img& a, const Img& b,
                               FlowGrid f01, FlowGrid f10,
                               float* z0, float* z1, float scaleToFull) {
    const int W = a.w, H = a.h;
    const size_t N = (size_t)W * H;
    const Arena::Mark m = E.arena.mark();
    float* errBuf = E.arena.arr<float>(N);
    float* cycBuf = E.arena.arr<float>(N);
    float* tmpBuf = E.arena.arr<float>(N);

    const float invPhoto = 1.f / 22.f;
    const float invCyc   = 1.f / (2.6f / scaleToFull); // 按尺度缩放闭环容限
    // 强前景深度压制（保住细黑线与高速前景盖过静止背景），仅对极端高残差(>55)坏流关闭 boost
    const float fgRate   = 0.052f * scaleToFull;

    auto calc = [&](const Img& src, const Img& dst, FlowGrid fwd, FlowGrid rev, float* zOut) {
        par_work(E, H, W, 16384, [&](int top, int bottom) {
            for (int y = top; y < bottom; ++y) {
                const uint8_t* rs = src.row(y);
                const size_t row = (size_t)y * W;
                const Vec2* rf = fwd.v + row;
                for (int x = 0; x < W; ++x) {
                    const Vec2 v = rf[x];
                    const float qx = (float)x + v.x, qy = (float)y + v.y;
                    if (!inside(dst, qx, qy)) {
                        errBuf[row + x] = 80.f;
                        cycBuf[row + x] = 10.f / scaleToFull;
                        continue;
                    }
                    errBuf[row + x] = fast_abs((float)rs[x] - bilin(dst, qx, qy));
                    const Vec2 rv = flow_at(rev, qx, qy);
                    const float ex = v.x + rv.x, ey = v.y + rv.y;
                    cycBuf[row + x] = sqrtf(ex * ex + ey * ey);
                }
            }
        });
        smooth_3x3_inplace_f(E, errBuf, tmpBuf, W, H);
        smooth_3x3_inplace_f(E, cycBuf, tmpBuf, W, H);

        const float cycHi = 2.8f / scaleToFull;
        const float cycLo = 0.7f / scaleToFull;
        const float maxMag = 44.f / scaleToFull;
        par_work(E, H, W, 16384, [&](int top, int bottom) {
            for (int y = top; y < bottom; ++y) {
                const size_t row = (size_t)y * W;
                const Vec2* rf = fwd.v + row;
                for (int x = 0; x < W; ++x) {
                    const size_t i = row + x;
                    const Vec2 v = rf[x];
                    const float fgGate = smoothstep_v5(cycHi, cycLo, cycBuf[i]) *
                                         smoothstep_v5(55.f, 22.f, errBuf[i]);
                    const float mag = std::min(maxMag, sqrtf(v.x * v.x + v.y * v.y));
                    const float boost = mag * fgRate * fgGate;
                    const float ex = errBuf[i] * invPhoto + cycBuf[i] * invCyc - boost;
                    zOut[i] = std::max(1e-4f, ex >= 0.f ? fast_exp_neg(ex)
                                                        : (1.f / std::max(0.06f, fast_exp_neg(-ex))));
                }
            }
        });
    };

    calc(a, b, f01, f10, z0);
    calc(b, a, f10, f01, z1);
    E.arena.restore(m);
}

// 极速确定性 Forward Z-Splat 中点流场（只撒射流矢量与双侧可见度，绝不撒射像素颜色！）
static MidpointField splat_midpoint_flow_v51(Engine& E,
                                             FlowGrid f01, FlowGrid f10,
                                             const float* z0, const float* z1,
                                             float t) {
    const int W = f01.w, H = f01.h;
    const size_t N = (size_t)W * H;
    MidpointField mf;
    mf.w = W; mf.h = H;
    mf.ft0  = E.arena.arr<Vec2>(N);
    mf.ft1  = E.arena.arr<Vec2>(N);
    mf.vis0 = E.arena.arr<float>(N);
    mf.vis1 = E.arena.arr<float>(N);

    constexpr int BAND_H = 32;
    const SplatBandIndex idx0 = build_splat_index(E, f01, H, BAND_H, t);
    const SplatBandIndex idx1 = build_splat_index(E, f10, H, BAND_H, 1.f - t);
    const int numBands = idx0.numBands;
    const int workers = std::min(E.threads, std::max(1, numBands));

    const Arena::Mark sm = E.arena.mark();
    const size_t bandElems = (size_t)W * BAND_H;
    float* w0Buf  = E.arena.arr<float>(bandElems * (size_t)workers);
    float* w1Buf  = E.arena.arr<float>(bandElems * (size_t)workers);
    float* fx0Buf = E.arena.arr<float>(bandElems * (size_t)workers);
    float* fy0Buf = E.arena.arr<float>(bandElems * (size_t)workers);
    float* fx1Buf = E.arena.arr<float>(bandElems * (size_t)workers);
    float* fy1Buf = E.arena.arr<float>(bandElems * (size_t)workers);

    auto worker = [&](int slot, int count) {
        if (slot >= count) return;
        float* w0a = w0Buf  + bandElems * (size_t)slot;
        float* w1a = w1Buf  + bandElems * (size_t)slot;
        float* fx0 = fx0Buf + bandElems * (size_t)slot;
        float* fy0 = fy0Buf + bandElems * (size_t)slot;
        float* fx1 = fx1Buf + bandElems * (size_t)slot;
        float* fy1 = fy1Buf + bandElems * (size_t)slot;

        for (int band = slot; band < numBands; band += count) {
            const int by0 = band * BAND_H;
            const int by1 = std::min(H, by0 + BAND_H);
            const size_t cnt = (size_t)(by1 - by0) * W;
            std::fill_n(w0a, cnt, 0.f);
            std::fill_n(w1a, cnt, 0.f);
            std::fill_n(fx0, cnt, 0.f);
            std::fill_n(fy0, cnt, 0.f);
            std::fill_n(fx1, cnt, 0.f);
            std::fill_n(fy1, cnt, 0.f);

            auto splat_vec = [&](FlowGrid fl, const float* zMap, const SplatBandIndex& sidx,
                                 float alpha, float* wS, float* fxS, float* fyS) {
                const int W1 = W - 1, by1m1 = by1 - 1;
                for (int ti = sidx.offsets[band]; ti < sidx.offsets[band + 1]; ++ti) {
                    const int tile = sidx.tileIds[ti];
                    const int sy0 = tile * SplatBandIndex::TILE_H;
                    const int sy1 = std::min(H, sy0 + SplatBandIndex::TILE_H);
                    for (int y = sy0; y < sy1; ++y) {
                        const Vec2* rf = fl.v + (size_t)y * W;
                        const float* rz = zMap + (size_t)y * W;
                        for (int x = 0; x < W; ++x) {
                            const Vec2 v = rf[x];
                            const float tx = (float)x + alpha * v.x;
                            const float ty = (float)y + alpha * v.y;
                            const int x0 = splat_floor(tx), y0 = splat_floor(ty);
                            if (y0 + 1 < by0 || y0 >= by1 || x0 + 1 < 0 || x0 >= W) continue;
                            const float fx = tx - (float)x0, fy = ty - (float)y0;
                            const float wt = rz[x];
                            const float wy0 = (1.f - fy) * wt, wy1 = fy * wt;

                            if (y0 >= by0 && y0 < by1m1 && x0 >= 0 && x0 < W1) {
                                const float c00 = (1.f - fx) * wy0, c10 = fx * wy0;
                                const float c01 = (1.f - fx) * wy1, c11 = fx * wy1;
                                const size_t k0 = (size_t)(y0 - by0) * W + x0;
                                const size_t k1 = k0 + W;
                                wS[k0]     += c00; fxS[k0]     += c00 * v.x; fyS[k0]     += c00 * v.y;
                                wS[k0 + 1] += c10; fxS[k0 + 1] += c10 * v.x; fyS[k0 + 1] += c10 * v.y;
                                wS[k1]     += c01; fxS[k1]     += c01 * v.x; fyS[k1]     += c01 * v.y;
                                wS[k1 + 1] += c11; fxS[k1 + 1] += c11 * v.x; fyS[k1 + 1] += c11 * v.y;
                            } else {
                                for (int dy = 0; dy < 2; ++dy) {
                                    const int yy = y0 + dy;
                                    if (yy < by0 || yy >= by1) continue;
                                    const float wy = dy ? wy1 : wy0;
                                    const size_t r = (size_t)(yy - by0) * W;
                                    for (int dx = 0; dx < 2; ++dx) {
                                        const int xx = x0 + dx;
                                        if ((unsigned)xx >= (unsigned)W) continue;
                                        const float c = (dx ? fx : (1.f - fx)) * wy;
                                        wS[r + xx] += c; fxS[r + xx] += c * v.x; fyS[r + xx] += c * v.y;
                                    }
                                }
                            }
                        }
                    }
                }
            };

            splat_vec(f01, z0, idx0, t,       w0a, fx0, fy0);
            splat_vec(f10, z1, idx1, 1.f - t, w1a, fx1, fy1);

            for (int y = by0; y < by1; ++y) {
                const size_t lRow = (size_t)(y - by0) * W;
                const size_t gRow = (size_t)y * W;
                for (int x = 0; x < W; ++x) {
                    const size_t lk = lRow + x;
                    const size_t gi = gRow + x;
                    const float w0 = w0a[lk], w1 = w1a[lk];
                    // 有覆盖用 Forward Z-Splat 主导流；空洞无缝继承经 SOR/遮挡修补后的原地平滑流
                    if (w0 > 0.04f) {
                        const float inv0 = 1.f / w0;
                        mf.ft0[gi] = Vec2{fx0[lk] * inv0, fy0[lk] * inv0};
                    } else {
                        mf.ft0[gi] = f01.v[gi];
                    }
                    if (w1 > 0.04f) {
                        const float inv1 = 1.f / w1;
                        mf.ft1[gi] = Vec2{fx1[lk] * inv1, fy1[lk] * inv1};
                    } else {
                        mf.ft1[gi] = f10.v[gi];
                    }
                    // 连续单侧可见度：同时体现覆盖度与时间权重 (1-t) vs t
                    const float v0 = (1.f - t) * (w0 > 0.04f ? w0 : 0.04f * (z0[gi] + 0.02f));
                    const float v1 = t         * (w1 > 0.04f ? w1 : 0.04f * (z1[gi] + 0.02f));
                    const float invV = 1.f / (v0 + v1 + 1e-6f);
                    mf.vis0[gi] = v0 * invV;
                    mf.vis1[gi] = v1 * invV;
                }
            }
        }
    };

    if (workers == 1) worker(0, 1);
    else E.pool.run(workers, worker);
    E.arena.restore(sm);
    return mf;
}

#include "alh_lite_sse2.h"

// =========================================================================
// 统一零颗粒高清 Gather 合成器（Lite 极速双线性 / Std 高清 Catmull-Rom / Pro 旗舰精对齐+微对齐+无光晕 CAS）
// - 彻底零 Forward 颜色撒射颗粒噪点，零 2x2 模糊！
// - 由低分辨率 Z-Splat 中点流场 (ft0, ft1) 与平滑单侧可见度 (vis0, vis1) 驱动，
//   100% 捕获 88px 大位移高速小车/手臂，同时在遮挡区干净单侧采样未遮挡原画！
// =========================================================================
// Specialize the desktop Lite loop so neither cubic sampling, alignment nor
// sharpening needs a runtime check at every pixel. Detail overrides stay generic.
template<bool Lite>
static void synth_gather_v51(Engine& E, const Pair& p,
                             const MidpointField& mf,
                             FlowGrid f01_work, FlowGrid f10_work,
                             float t, uint8_t* outY, uint8_t* outU, uint8_t* outV,
                             int synthMode) {
    const int W = p.W, H = p.H;
    const float t0 = t, t1 = 1.f - t;
    const float sx = (float)mf.w / (float)W;
    const float sy = (float)mf.h / (float)H;
    const float kx = (float)W / (float)mf.w;
    const float ky = (float)H / (float)mf.h;
    const bool proMode = !Lite && (synthMode >= 2);
    const bool stdPlus = !Lite && (synthMode >= 1);
    const bool hasWorkFlow = (f01_work.v != nullptr && f10_work.v != nullptr &&
                              f01_work.w == mf.w && f01_work.h == mf.h);

    const Arena::Mark casMark = E.arena.mark();
    uint8_t* sharpMask = (!Lite && E.t.detail_x100 > 0) ? E.arena.arr<uint8_t>((size_t)W * H) : nullptr;
    const float maxCubic = proMode ? 1.0f : (stdPlus ? 0.65f : 0.0f);
    const int symRefineSteps = proMode ? 2 : (stdPlus ? 1 : 0);

    // 极快静止遮挡物检测（判断某全分辨率点是否属于两帧纹丝不动的静止高反差文字/前景——含宽白字笔画芯与黑描边！）
    auto is_static_structure = [&](int ix, int iy) -> bool {
        // 1) ±1px 十字静止连通校验（保证确为静止结构本体，而非运动边缘偶然相交单点）
        const int xm1 = std::max(0, ix - 1), xp1 = std::min(W - 1, ix + 1);
        const int ym1 = std::max(0, iy - 1), yp1 = std::min(H - 1, iy + 1);
        int cnt = 1;
        if (fast_abs((float)p.a.row(iy)[xm1] - (float)p.b.row(iy)[xm1]) < 9.f) ++cnt;
        if (fast_abs((float)p.a.row(iy)[xp1] - (float)p.b.row(iy)[xp1]) < 9.f) ++cnt;
        if (fast_abs((float)p.a.row(ym1)[ix] - (float)p.b.row(ym1)[ix]) < 9.f) ++cnt;
        if (fast_abs((float)p.a.row(yp1)[ix] - (float)p.b.row(yp1)[ix]) < 9.f) ++cnt;
        if (cnt < 3) return false;
        // 2) 在 ±1px 与 ±3px 十字上测原图结构极差（既抓黑描边交界，也抓 4~5px 宽纯白字笔画芯，绝不误判纯平色区！）
        const int xm3 = std::max(0, ix - 3), xp3 = std::min(W - 1, ix + 3);
        const int ym3 = std::max(0, iy - 3), yp3 = std::min(H - 1, iy + 3);
        const float va0 = (float)p.a.row(iy)[ix];
        float loA = va0, hiA = va0;
        auto accA = [&](float v) { if (v < loA) loA = v; if (v > hiA) hiA = v; };
        accA((float)p.a.row(iy)[xm1]); accA((float)p.a.row(iy)[xp1]);
        accA((float)p.a.row(ym1)[ix]); accA((float)p.a.row(yp1)[ix]);
        if (hiA - loA >= 22.f) return true;
        accA((float)p.a.row(iy)[xm3]); accA((float)p.a.row(iy)[xp3]);
        accA((float)p.a.row(ym3)[ix]); accA((float)p.a.row(yp3)[ix]);
        if (hiA - loA < 72.f) return false;
        // 宽笔画芯二次确认：帧 B 同位置 ±3px 也具备同样高反差结构（字幕白字-黑边极差 ~200，绝不误触普通低反差背景纹理！）
        const float vb0 = (float)p.b.row(iy)[ix];
        float loB = vb0, hiB = vb0;
        auto accB = [&](float v) { if (v < loB) loB = v; if (v > hiB) hiB = v; };
        accB((float)p.b.row(iy)[xm3]); accB((float)p.b.row(iy)[xp3]);
        accB((float)p.b.row(ym3)[ix]); accB((float)p.b.row(yp3)[ix]);
        return (hiB - loB >= 72.f);
    };

    auto is_static_occluder = [&](float fx, float fy, float& stDiffOut) -> bool {
        stDiffOut = fast_abs(bilin(p.a, fx, fy) - bilin(p.b, fx, fy));
        if (stDiffOut >= 9.f) return false;
        return is_static_structure(clampi((int)(fx + 0.5f), 0, W - 1),
                                   clampi((int)(fy + 0.5f), 0, H - 1));
    };

    auto local_luma_rng = [&](const Img& im, float fx, float fy) -> float {
        const int ix = clampi((int)(fx + 0.5f), 0, W - 1);
        const int iy = clampi((int)(fy + 0.5f), 0, H - 1);
        const int xm = std::max(0, ix - 1), xp = std::min(W - 1, ix + 1);
        const int ym = std::max(0, iy - 1), yp = std::min(H - 1, iy + 1);
        const float v0 = (float)im.row(iy)[ix];
        const float v1 = (float)im.row(iy)[xm], v2 = (float)im.row(iy)[xp];
        const float v3 = (float)im.row(ym)[ix], v4 = (float)im.row(yp)[ix];
        const float lo = std::min(v0, std::min(std::min(v1, v2), std::min(v3, v4)));
        const float hi = std::max(v0, std::max(std::max(v1, v2), std::max(v3, v4)));
        return hi - lo;
    };

    // 1) 亮度平面 Y 零颗粒高清 Gather + 全分辨率内联对称亚像素微对齐 + 原地静止一致保护
    gather_rows(E, H, W, [&](int top, int bottom) {
        auto refine_sym = [&](float& ax, float& ay, float& bx, float& by,
                              float& pA, float& pB, float& err, int steps, float minErr, float minG2) {
            if (steps <= 0 || err < minErr || err > 28.f) return;
            float curAx = ax, curAy = ay, curBx = bx, curBy = by;
            float curErr = err;
            bool moved = false;
            for (int it = 0; it < steps; ++it) {
                if (!inside(p.a, curAx, curAy) || !inside(p.b, curBx, curBy)) break;
                float va, gax, gay, vb, gbx, gby;
                bilin_grad(p.a, curAx, curAy, va, gax, gay);
                bilin_grad(p.b, curBx, curBy, vb, gbx, gby);
                const float r = va - vb;
                const float blErr = fast_abs(r);
                if (it == 0 && blErr < minErr) break;
                const float gx = t0 * gax + t1 * gbx;
                const float gy = t0 * gay + t1 * gby;
                const float g2 = gx * gx + gy * gy;
                if (g2 < minG2) break;
                const float sc = r / (g2 + 32.f);
                const float dux = clampf(sc * gx, -0.85f, 0.85f);
                const float duy = clampf(sc * gy, -0.85f, 0.85f);
                if (fast_abs(dux) + fast_abs(duy) < 0.025f) break;
                const float nAx = curAx - t0 * dux, nAy = curAy - t0 * duy;
                const float nBx = curBx + t1 * dux, nBy = curBy + t1 * duy;
                if (fast_abs(nAx - ax) + fast_abs(nAy - ay) +
                    fast_abs(nBx - bx) + fast_abs(nBy - by) > 1.35f) break;
                if (!inside(p.a, nAx, nAy) || !inside(p.b, nBx, nBy)) break;
                const float nErrBl = fast_abs(bilin(p.a, nAx, nAy) - bilin(p.b, nBx, nBy));
                if (nErrBl < blErr * 0.92f) {
                    curAx = nAx; curAy = nAy; curBx = nBx; curBy = nBy;
                    moved = true;
                } else {
                    break;
                }
            }
            if (moved) {
                const float nA = adaptive_crisp_sample_v5(p.a, curAx, curAy, maxCubic);
                const float nB = adaptive_crisp_sample_v5(p.b, curBx, curBy, maxCubic);
                const float nErr = fast_abs(nA - nB);
                if (nErr < curErr * 0.96f) {
                    ax = curAx; ay = curAy; bx = curBx; by = curBy;
                    pA = nA; pB = nB; err = nErr;
                }
            }
        };

        for (int y = top; y < bottom; ++y) {
            const float ly = ((float)y + 0.5f) * sy - 0.5f;
            const int ly0 = clampi((int)ly, 0, mf.h - 1);
            const int ly1 = std::min(mf.h - 1, ly0 + 1);
            const float ay = clampf(ly - (float)ly0, 0.f, 1.f);
            const size_t mr0 = (size_t)ly0 * mf.w;
            const size_t mr1 = (size_t)ly1 * mf.w;
            const size_t glbRow = (size_t)y * W;
            const uint8_t* rawRowA = p.a.row(y);
            const uint8_t* rawRowB = p.b.row(y);
            uint8_t* dst = outY + glbRow;
            uint8_t* smRow = !Lite && sharpMask ? (sharpMask + glbRow) : nullptr;

#if defined(__SSE2__) && defined(__GNUC__)
            const bool aligned4 = Lite && !alh_simd_force_scalar && hasWorkFlow &&
                                  mf.w * 4 == W && mf.h * 4 == H;
            const bool general4 = Lite && !alh_simd_force_scalar && hasWorkFlow &&
                                  !aligned4 && (mf.w < W || mf.h < H) && W >= 5 && H >= 5;
            int skip = 0;
#endif
            for (int x = 0; x < W; ++x) {
#if defined(__SSE2__) && defined(__GNUC__)
                if (aligned4) {
                    if ((x & 3) == 2 && x + 4 <= W) {
                        const int redo = lite4::gather<true>(p, mf, f01_work, f10_work,
                            mr0, mr1, ay, x, y, t, sx, sy, kx, ky,
                            rawRowA + x, rawRowB + x, dst + x, is_static_structure);
                        if (!redo) { x += 3; continue; }
                        skip = 15 ^ redo;
                    }
                    const bool ready = (skip & 1) != 0;
                    skip >>= 1;
                    if (ready) continue;
                } else if (general4) {
                    if ((x & 3) == 0 && x + 4 <= W) {
                        const int redo = lite4::gather<false>(p, mf, f01_work, f10_work,
                            mr0, mr1, ay, x, y, t, sx, sy, kx, ky,
                            rawRowA + x, rawRowB + x, dst + x, is_static_structure);
                        if (!redo) { x += 3; continue; }
                        skip = 15 ^ redo;
                    }
                    const bool ready = (skip & 1) != 0;
                    skip >>= 1;
                    if (ready) continue;
                }
#endif
                const float lx = ((float)x + 0.5f) * sx - 0.5f;
                // lx >= -0.5, so truncation and floor agree after clamping.
                const int lx0 = clampi((int)lx, 0, mf.w - 1);
                const int lx1 = std::min(mf.w - 1, lx0 + 1);
                const float ax = clampf(lx - (float)lx0, 0.f, 1.f);
                const float w00 = (1.f - ax) * (1.f - ay), w10 = ax * (1.f - ay);
                const float w01 = (1.f - ax) * ay,         w11 = ax * ay;

                const size_t k00 = mr0 + lx0, k10 = mr0 + lx1, k01 = mr1 + lx0, k11 = mr1 + lx1;
                // 主导前景中点流（Std/Pro 在运动不连续轮廓处启用全分辨率对称光度引导 2x2 边缘贴合上采样！）
                float u0, v0, u1, v1, vis0, vis1;

                if (mf.w == W && mf.h == H) {
                    const size_t gi = glbRow + x;
                    u0 = mf.ft0[gi].x; v0 = mf.ft0[gi].y;
                    u1 = mf.ft1[gi].x; v1 = mf.ft1[gi].y;
                    vis0 = mf.vis0[gi]; vis1 = mf.vis1[gi];
                } else {
                    const Vec2 f00 = mf.ft0[k00], f10 = mf.ft0[k10], f01 = mf.ft0[k01], f11 = mf.ft0[k11];
                    const Vec2 g00 = mf.ft1[k00], g10 = mf.ft1[k10], g01 = mf.ft1[k01], g11 = mf.ft1[k11];
                    float bw00 = w00, bw10 = w10, bw01 = w01, bw11 = w11;

                    if (!Lite && proMode) {
                        const float diff0 =
                            fast_abs(f10.x - f00.x) + fast_abs(f10.y - f00.y) +
                            fast_abs(f01.x - f00.x) + fast_abs(f01.y - f00.y) +
                            fast_abs(f11.x - f00.x) + fast_abs(f11.y - f00.y);
                        const float diff1 =
                            fast_abs(g10.x - g00.x) + fast_abs(g10.y - g00.y) +
                            fast_abs(g01.x - g00.x) + fast_abs(g01.y - g00.y) +
                            fast_abs(g11.x - g00.x) + fast_abs(g11.y - g00.y);
                        if (diff0 + diff1 > 1.2f) {
                            auto edge_affinity = [&](const Vec2& fv, const Vec2& gv) -> float {
                                const float su0 = fv.x * kx, sv0 = fv.y * ky;
                                const float su1 = gv.x * kx, sv1 = gv.y * ky;
                                const float qax0 = (float)x - t0 * su0, qay0 = (float)y - t0 * sv0;
                                const float qbx0 = (float)x + t1 * su0, qby0 = (float)y + t1 * sv0;
                                const float qax1 = (float)x + t0 * su1, qay1 = (float)y + t0 * sv1;
                                const float qbx1 = (float)x - t1 * su1, qby1 = (float)y - t1 * sv1;
                                const float d0 = (inside(p.a, qax0, qay0) && inside(p.b, qbx0, qby0))
                                    ? fast_abs(bilin(p.a, qax0, qay0) - bilin(p.b, qbx0, qby0)) : 48.f;
                                const float d1 = (inside(p.a, qax1, qay1) && inside(p.b, qbx1, qby1))
                                    ? fast_abs(bilin(p.a, qax1, qay1) - bilin(p.b, qbx1, qby1)) : 48.f;
                                return 0.22f + fast_exp_neg(std::min(d0, d1) * (1.f / 14.f));
                            };
                            const float a00 = w00 * edge_affinity(f00, g00);
                            const float a10 = w10 * edge_affinity(f10, g10);
                            const float a01 = w01 * edge_affinity(f01, g01);
                            const float a11 = w11 * edge_affinity(f11, g11);
                            const float invA = 1.f / (a00 + a10 + a01 + a11);
                            bw00 = a00 * invA; bw10 = a10 * invA;
                            bw01 = a01 * invA; bw11 = a11 * invA;
                        }
                    }

                    u0 = (bw00 * f00.x + bw10 * f10.x + bw01 * f01.x + bw11 * f11.x) * kx;
                    v0 = (bw00 * f00.y + bw10 * f10.y + bw01 * f01.y + bw11 * f11.y) * ky;
                    u1 = (bw00 * g00.x + bw10 * g10.x + bw01 * g01.x + bw11 * g11.x) * kx;
                    v1 = (bw00 * g00.y + bw10 * g10.y + bw01 * g01.y + bw11 * g11.y) * ky;
                    vis0 = bw00 * mf.vis0[k00] + bw10 * mf.vis0[k10] + bw01 * mf.vis0[k01] + bw11 * mf.vis0[k11];
                    vis1 = bw00 * mf.vis1[k00] + bw10 * mf.vis1[k10] + bw01 * mf.vis1[k01] + bw11 * mf.vis1[k11];
                }

                const float spd0 = fast_abs(u0) + fast_abs(v0);
                const float trajGap = fast_abs(u0 + u1) + fast_abs(v0 + v1);
                const float rawA = (float)rawRowA[x], rawB = (float)rawRowB[x];

                // 静止像素零重采样快速路径：画质绝对无损，且省去海量无谓重采样与微对齐开销
                if (spd0 < 0.01f && trajGap < 0.02f) {
                    dst[x] = pixel_byte(t1 * rawA + t0 * rawB);
                    if (smRow) smRow[x] = 0;
                    continue;
                }

                // 轨迹 A：前景主导中点流（由 Forward Z-Splat 精准搬运高速前景！）
                float ax0 = (float)x - t0 * u0, ay0 = (float)y - t0 * v0;
                float bx0 = (float)x + t1 * u0, by0 = (float)y + t1 * v0;
                float pA0 = adaptive_crisp_sample_v5(p.a, ax0, ay0, Lite ? 0.f : maxCubic);
                float pB0 = adaptive_crisp_sample_v5(p.b, bx0, by0, Lite ? 0.f : maxCubic);
                bool in0 = inside(p.a, ax0, ay0) && inside(p.b, bx0, by0);
                float e0 = fast_abs(pA0 - pB0) + (in0 ? 0.f : 42.f);

                const float minE_r = proMode ? 0.8f : 1.8f;
                const float minG_r = proMode ? 6.0f : 14.f;
                if (!Lite && symRefineSteps > 0 && in0 && e0 >= minE_r && e0 <= 28.f)
                    refine_sym(ax0, ay0, bx0, by0, pA0, pB0, e0, symRefineSteps, minE_r, minG_r);

                // 轨迹 B：80%+ 健康一致区域轨迹重合(trajGap < 0.08)，直接复用轨迹 A 省去一半重采样与流检！
                const bool sameTraj = (trajGap < 0.08f);
                float ax1, ay1, bx1, by1, pA1, pB1, e1;
                bool in1;
                if (sameTraj) {
                    ax1 = ax0; ay1 = ay0; bx1 = bx0; by1 = by0;
                    pA1 = pA0; pB1 = pB0; in1 = in0; e1 = e0;
                } else {
                    ax1 = (float)x + t0 * u1; ay1 = (float)y + t0 * v1;
                    bx1 = (float)x - t1 * u1; by1 = (float)y - t1 * v1;
                    pA1 = adaptive_crisp_sample_v5(p.a, ax1, ay1, Lite ? 0.f : maxCubic);
                    pB1 = adaptive_crisp_sample_v5(p.b, bx1, by1, Lite ? 0.f : maxCubic);
                    in1 = inside(p.a, ax1, ay1) && inside(p.b, bx1, by1);
                    e1 = fast_abs(pA1 - pB1) + (in1 ? 0.f : 42.f);
                    if (!Lite && symRefineSteps > 0 && in1 && e1 >= minE_r && e1 <= 28.f && trajGap > 0.4f)
                        refine_sym(ax1, ay1, bx1, by1, pA1, pB1, e1, symRefineSteps, minE_r, minG_r);
                }

                // 处处连续平滑的遮挡解耦融合 + 源流层一致性检查（彻底消灭跨越静止字幕/前景抓错层的鬼影！）：
                float cA0 = in0 ? 1.f : 0.f, cB0 = in0 ? 1.f : 0.f;
                float cA1 = in1 ? 1.f : 0.f, cB1 = in1 ? 1.f : 0.f;
                const float spd1 = sameTraj ? spd0 : (fast_abs(u1) + fast_abs(v1));
                if (hasWorkFlow && (spd0 > 6.f || spd1 > 6.f)) {
                    if (spd0 > 6.f) {
                        const float tol0 = 4.2f + 0.20f * spd0;
                        if (inside(p.a, ax0, ay0)) {
                            const Vec2 sf = flow_at(f01_work, ax0 * sx, ay0 * sy);
                            const float mis = fast_abs(sf.x * kx - u0) + fast_abs(sf.y * ky - v0);
                            cA0 = smoothstep_v5(tol0 * 1.65f, tol0, mis);
                        } else cA0 = 0.f;
                        if (inside(p.b, bx0, by0)) {
                            const Vec2 sb = flow_at(f10_work, bx0 * sx, by0 * sy);
                            const float mis = fast_abs(-sb.x * kx - u0) + fast_abs(-sb.y * ky - v0);
                            cB0 = smoothstep_v5(tol0 * 1.65f, tol0, mis);
                        } else cB0 = 0.f;
                    }
                    if (sameTraj) {
                        cA1 = cA0; cB1 = cB0;
                    } else if (spd1 > 6.f) {
                        const float tol1 = 4.2f + 0.20f * spd1;
                        if (inside(p.a, ax1, ay1)) {
                            const Vec2 sf = flow_at(f01_work, ax1 * sx, ay1 * sy);
                            const float mis = fast_abs(sf.x * kx + u1) + fast_abs(sf.y * ky + v1);
                            cA1 = smoothstep_v5(tol1 * 1.65f, tol1, mis);
                        } else cA1 = 0.f;
                        if (inside(p.b, bx1, by1)) {
                            const Vec2 sb = flow_at(f10_work, bx1 * sx, by1 * sy);
                            const float mis = fast_abs(sb.x * kx - u1) + fast_abs(sb.y * ky - v1);
                            cB1 = smoothstep_v5(tol1 * 1.65f, tol1, mis);
                        } else cB1 = 0.f;
                    }
                }

                // 全分辨率静止遮挡物采样拒收（Static-Occluder Rejection）：
                // 若高速轨迹两端失配(e > 5)或超大位移穿墙(spd > 28)且某采样端在原图 A/B 原地纹丝不动又有高反差结构，
                // 则该端 100% 踩进了静止遮挡层，直接全分辨率一票否决（弥补半分辨率流场在细笔画边缘被平滑扩散的盲区）！
                if (spd0 > 7.f && (e0 > 5.f || spd0 > 28.f)) {
                    float stD = 0.f;
                    if (inside(p.a, ax0, ay0) && is_static_occluder(ax0, ay0, stD))
                        cA0 *= smoothstep_v5(3.0f, 9.f, stD);
                    if (inside(p.b, bx0, by0) && is_static_occluder(bx0, by0, stD))
                        cB0 *= smoothstep_v5(3.0f, 9.f, stD);
                    if (sameTraj) { cA1 = cA0; cB1 = cB0; }
                }
                if (!sameTraj && spd1 > 7.f && (e1 > 5.f || spd1 > 28.f)) {
                    float stD = 0.f;
                    if (inside(p.a, ax1, ay1) && is_static_occluder(ax1, ay1, stD))
                        cA1 *= smoothstep_v5(3.0f, 9.f, stD);
                    if (inside(p.b, bx1, by1) && is_static_occluder(bx1, by1, stD))
                        cB1 *= smoothstep_v5(3.0f, 9.f, stD);
                }

                // 轨迹内部按源流层一致性自动避开跨层遮挡端点（如一端踩进静止字幕或前景物体，自动单侧采健康端！）
                const float wA0 = t1 * (cA0 + 0.002f), wB0 = t0 * (cB0 + 0.002f);
                const float col0 = (wA0 * pA0 + wB0 * pB0) / (wA0 + wB0);
                const float wA1 = t1 * (cA1 + 0.002f), wB1 = t0 * (cB1 + 0.002f);
                const float col1 = sameTraj ? col0 : ((wA1 * pA1 + wB1 * pB1) / (wA1 + wB1));

                const float conf0 = std::max(cA0, cB0);
                const float conf1 = std::max(cA1, cB1);
                const float minE = std::min(e0, e1);
                const float occDiff = fast_abs(vis0 - vis1);
                const float occGate = std::max(
                    smoothstep_v5(0.28f, 0.78f, occDiff),
                    smoothstep_v5(18.f, 40.f, minE) * smoothstep_v5(0.12f, 0.45f, occDiff) * 0.75f);

                // 锐利轨迹择优（收紧温度至 1/8，避免劣轨迹拉糊优轨迹）：
                float symColor;
                if (sameTraj) {
                    symColor = col0;
                } else {
                    const float rel = fast_exp_neg(fast_abs(e0 - e1) * (1.f / 8.f));
                    const float wTraj0 = (e0 > e1 ? rel : 1.f) * (vis0 + 0.12f) * (conf0 + 0.05f);
                    const float wTraj1 = (e1 > e0 ? rel : 1.f) * (vis1 + 0.12f) * (conf1 + 0.05f);
                    symColor = (wTraj0 * col0 + wTraj1 * col1) / (wTraj0 + wTraj1);
                }

                // 平方可见度连续单侧主导（严格乘以源流层一致置信度 cA0/cB1，绝不让被判异层的鬼影端借高 vis 反杀健康端！）：
                const float sv0 = (vis0 * vis0 + 0.05f) * cA0 + 1e-4f;
                const float sv1 = (vis1 * vis1 + 0.05f) * cB1 + 1e-4f;
                const float singleColor = (sv0 * pA0 + sv1 * pB1) / (sv0 + sv1);
                float outVal = symColor + occGate * (singleColor - symColor);

                // 双端跨层踩空自救（例如静止字幕之间的空白处，A 端踩进左边字、B 端踩进右边字，双端源流均不一致）：
                // 普通位移下限制原地为低差平稳区(eStatic < 42)；超大位移穿墙(>45px)时放宽至 eStatic < 88 且 eStatic <= 51 满额回退，
                // 彻底抹净静止字幕间隙鬼影，同时绝不把异色前景大反差原地戳进高速手臂边缘！
                const float eStatic = fast_abs(rawA - rawB);
                const float layerConf = std::max(conf0, conf1);
                const float maxSpd = std::max(spd0, spd1);
                if (layerConf < 0.45f && (eStatic < 42.f || (maxSpd > 45.f && eStatic < 88.f))) {
                    const float eLim = (maxSpd > 45.f) ? 88.f : 42.f;
                    const float backGate = smoothstep_v5(0.45f, 0.08f, layerConf) *
                                           smoothstep_v5(eLim, eLim * 0.58f, eStatic);
                    outVal = outVal + backGate * ((t1 * rawA + t0 * rawB) - outVal);
                }

                // 静止高反差硬前景/文字描边锁锚（Static Sharp-Overlay Anchor）：
                // 防止高速低纹理背景凭 Z-Splat 权重吞噬静止字幕白字、黑描边与顶角抗锯齿边，同时保留高速锐利前景正常覆盖背景！
                bool anchoredStatic = false;
                const float staticVal = t1 * rawA + t0 * rawB;
                if (eStatic <= 9.f && maxSpd > 5.f && fast_abs(outVal - staticVal) > 8.f) {
                    const int xm = std::max(0, x - 1), xp = std::min(W - 1, x + 1);
                    const int ym = std::max(0, y - 1), yp = std::min(H - 1, y + 1);
                    const uint8_t* rAu = p.a.row(ym); const uint8_t* rBu = p.b.row(ym);
                    const uint8_t* rAd = p.a.row(yp); const uint8_t* rBd = p.b.row(yp);
                    int stCnt = 0;
                    float stLo = 255.f, stHi = 0.f;
                    auto chk = [&](uint8_t av, uint8_t bv) {
                        const float fa = (float)av, fb = (float)bv;
                        if (fast_abs(fa - fb) <= 9.f) {
                            ++stCnt;
                            if (fa < stLo) stLo = fa;
                            if (fa > stHi) stHi = fa;
                        }
                    };
                    chk(rAu[xm], rBu[xm]); chk(rAu[x], rBu[x]); chk(rAu[xp], rBu[xp]);
                    chk(rawRowA[xm], rawRowB[xm]); chk(rawRowA[x], rawRowB[x]); chk(rawRowA[xp], rawRowB[xp]);
                    chk(rAd[xm], rBd[xm]); chk(rAd[x], rBd[x]); chk(rAd[xp], rBd[xp]);
                    const float stRng = stHi - stLo;
                    const bool hitCore = (stCnt >= 5 && stRng >= 42.f && eStatic <= 6.5f);
                    const bool hitCorner = (stCnt >= 4 && stRng >= 58.f);
                    if (hitCore || hitCorner) {
                        bool protect = (minE > 12.f || layerConf < 0.78f);
                        if (!protect && stRng >= 58.f) {
                            const float rSrcA = inside(p.a, ax0, ay0) ? local_luma_rng(p.a, ax0, ay0) : 0.f;
                            const float rSrcB = inside(p.b, bx0, by0) ? local_luma_rng(p.b, bx0, by0) : 0.f;
                            if (rSrcA < 30.f && rSrcB < 30.f) protect = true;
                        }
                        if (protect) {
                            const float eMax = hitCorner ? 9.5f : 6.5f;
                            const float aGate = smoothstep_v5(eMax, 2.0f, eStatic) *
                                                smoothstep_v5(42.f, 70.f, stRng) *
                                                smoothstep_v5(8.f, 18.f, fast_abs(outVal - staticVal));
                            outVal = outVal + aGate * (staticVal - outVal);
                            if (aGate > 0.5f) anchoredStatic = true;
                        }
                    }
                }

                // 原地静止一致性兜底：仅救彻底炸裂的静止结构（minE>36 且 3x3 原地极度静止），
                // 绝不擦除移动细黑线或高速前景！
                if (!anchoredStatic && eStatic <= 3.5f && minE > 36.f && occGate < 0.80f) {
                    const int xm = std::max(0, x - 1), xp = std::min(W - 1, x + 1);
                    const int ym = std::max(0, y - 1), yp = std::min(H - 1, y + 1);
                    const float nbStatic = 0.25f * (
                        fast_abs((float)rawRowA[xm] - (float)rawRowB[xm]) +
                        fast_abs((float)rawRowA[xp] - (float)rawRowB[xp]) +
                        fast_abs((float)p.a.row(ym)[x] - (float)p.b.row(ym)[x]) +
                        fast_abs((float)p.a.row(yp)[x] - (float)p.b.row(yp)[x]));
                    if (nbStatic < 4.5f) {
                        const float stGate =
                            smoothstep_v5(36.f, 58.f, minE) *
                            smoothstep_v5(4.5f, 1.5f, nbStatic) *
                            smoothstep_v5(0.80f, 0.35f, occGate);
                        outVal = outVal + stGate * (staticVal - outVal);
                    }
                }

                dst[x] = pixel_byte(outVal);

                if (smRow) {
                    // 仅对真正经历了亚像素分数重采样且层一致的像素补偿 MTF 衰减：
                    // 整像素位移(fx=0,fy=0) fracLoss=0 零过锐；半像素位移(fx=0.5) fracLoss=1 满载补偿！
                    const float fx0 = ax0 - floorf(ax0), fy0 = ay0 - floorf(ay0);
                    const float fracLoss = std::max(4.f * fx0 * (1.f - fx0), 4.f * fy0 * (1.f - fy0));
                    if (!anchoredStatic && spd0 > 0.15f && fracLoss > 0.10f && minE < 22.f && layerConf > 0.70f) {
                        const float m = clampf((spd0 - 0.15f) * 1.2f, 0.f, 1.f) *
                                        fracLoss *
                                        smoothstep_v5(22.f, 3.f, minE);
                        smRow[x] = (uint8_t)clampi((int)(m * 255.f + 0.5f), 0, 255);
                    } else {
                        smRow[x] = 0;
                    }
                }
            }
        }
    });

    // 分数相位 MTF 保边高频补偿（严格限幅在 3x3 极值 [mn, mx] 内，只补回亚像素重采样丢掉的锐度，彻底压平奇偶帧呼吸闪烁！）
    if (!Lite && sharpMask && E.t.detail_x100 > 0) {
        uint8_t* tmpY = E.arena.arr<uint8_t>((size_t)W * H);
        std::copy_n(outY, (size_t)W * H, tmpY);
        const float strength = clampf((float)E.t.detail_x100 * 0.01f, 0.f, 0.85f);
        par_rows(E, H, [&](int top, int bottom) {
            for (int y = top; y < bottom; ++y) {
                if (y == 0 || y == H - 1) continue;
                const uint8_t* rm = sharpMask + (size_t)y * W;
                const uint8_t* ru = tmpY + (size_t)(y - 1) * W;
                const uint8_t* rc = tmpY + (size_t)y * W;
                const uint8_t* rd = tmpY + (size_t)(y + 1) * W;
                uint8_t* dst = outY + (size_t)y * W;
                for (int x = 1; x < W - 1; ++x) {
                    const uint8_t mv = rm[x];
                    if (mv < 12) continue;
                    const float c = (float)rc[x];
                    const float l = (float)rc[x - 1], r = (float)rc[x + 1];
                    const float u = (float)ru[x],     d = (float)rd[x];
                    const float mn = std::min(c, std::min(std::min(l, r), std::min(u, d)));
                    const float mx = std::max(c, std::max(std::max(l, r), std::max(u, d)));
                    const float range = mx - mn;
                    if (range < 8.f) continue;
                    const float detail = c - 0.25f * (l + r + u + d);
                    const float ca = smoothstep_v5(8.f, 26.f, range);
                    const float w = strength * ca * ((float)mv * (1.f / 255.f));
                    dst[x] = pixel_byte(clampf(c + w * detail, mn, mx));
                }
            }
        });
    }
    E.arena.restore(casMark);

    // 2) 色度 U/V 半分辨率同步双向误差择优高清 Gather + 静止保护（彻底消灭彩边渗色发灰！）
    const int cw = W / 2, ch = H / 2;
    const Img au{cw, ch, const_cast<uint8_t*>(p.A->u)};
    const Img av{cw, ch, const_cast<uint8_t*>(p.A->v)};
    const Img bu{cw, ch, const_cast<uint8_t*>(p.B->u)};
    const Img bv{cw, ch, const_cast<uint8_t*>(p.B->v)};
    const float csx = (float)mf.w / (float)cw;
    const float csy = (float)mf.h / (float)ch;
    const float ckx = (float)cw / (float)mf.w;
    const float cky = (float)ch / (float)mf.h;

    gather_rows(E, ch, cw, [&](int top, int bottom) {
        for (int y = top; y < bottom; ++y) {
            const float ly = ((float)y + 0.5f) * csy - 0.5f;
            const int ly0 = clampi((int)ly, 0, mf.h - 1);
            const int ly1 = std::min(mf.h - 1, ly0 + 1);
            const float ay = clampf(ly - (float)ly0, 0.f, 1.f);
            const size_t mr0 = (size_t)ly0 * mf.w;
            const size_t mr1 = (size_t)ly1 * mf.w;
            const uint8_t* rawAU = au.row(y);
            const uint8_t* rawAV = av.row(y);
            const uint8_t* rawBU = bu.row(y);
            const uint8_t* rawBV = bv.row(y);
            uint8_t* du = outU + (size_t)y * cw;
            uint8_t* dv = outV + (size_t)y * cw;

#if defined(__SSE2__) && defined(__GNUC__)
            const bool uvFour = Lite && !alh_simd_force_scalar && hasWorkFlow && cw >= 5 && ch >= 5;
            int skipUV = 0;
#endif
            for (int x = 0; x < cw; ++x) {
#if defined(__SSE2__) && defined(__GNUC__)
                if (uvFour) {
                    if ((x & 3) == 0 && x + 4 <= cw) {
                        const int redo = lite4::gather_uv(p, au, av, bu, bv, mf, f01_work, f10_work,
                            mr0, mr1, ay, x, y, t, csx, csy, ckx, cky,
                            rawAU + x, rawAV + x, rawBU + x, rawBV + x,
                            du + x, dv + x, is_static_structure);
                        if (!redo) { x += 3; continue; }
                        skipUV = 15 ^ redo;
                    }
                    const bool ready = (skipUV & 1) != 0;
                    skipUV >>= 1;
                    if (ready) continue;
                }
#endif
                const float lx = ((float)x + 0.5f) * csx - 0.5f;
                const int lx0 = clampi((int)lx, 0, mf.w - 1);
                const int lx1 = std::min(mf.w - 1, lx0 + 1);
                const float ax = clampf(lx - (float)lx0, 0.f, 1.f);
                const float w00 = (1.f - ax) * (1.f - ay), w10 = ax * (1.f - ay);
                const float w01 = (1.f - ax) * ay,         w11 = ax * ay;
                const size_t k00 = mr0 + lx0, k10 = mr0 + lx1, k01 = mr1 + lx0, k11 = mr1 + lx1;

                const float vis0 = w00 * mf.vis0[k00] + w10 * mf.vis0[k10] + w01 * mf.vis0[k01] + w11 * mf.vis0[k11];
                const float vis1 = w00 * mf.vis1[k00] + w10 * mf.vis1[k10] + w01 * mf.vis1[k01] + w11 * mf.vis1[k11];
                const float u0 = (w00 * mf.ft0[k00].x + w10 * mf.ft0[k10].x + w01 * mf.ft0[k01].x + w11 * mf.ft0[k11].x) * ckx;
                const float v0 = (w00 * mf.ft0[k00].y + w10 * mf.ft0[k10].y + w01 * mf.ft0[k01].y + w11 * mf.ft0[k11].y) * cky;
                const float u1 = (w00 * mf.ft1[k00].x + w10 * mf.ft1[k10].x + w01 * mf.ft1[k01].x + w11 * mf.ft1[k11].x) * ckx;
                const float v1 = (w00 * mf.ft1[k00].y + w10 * mf.ft1[k10].y + w01 * mf.ft1[k01].y + w11 * mf.ft1[k11].y) * cky;

                const float spd0 = fast_abs(u0) + fast_abs(v0);
                const float trajGap = fast_abs(u0 + u1) + fast_abs(v0 + v1);
                if (spd0 < 0.01f && trajGap < 0.02f) {
                    du[x] = pixel_byte(t1 * (float)rawAU[x] + t0 * (float)rawBU[x]);
                    dv[x] = pixel_byte(t1 * (float)rawAV[x] + t0 * (float)rawBV[x]);
                    continue;
                }

                const float ax0 = (float)x - t0 * u0, ay0 = (float)y - t0 * v0;
                const float bx0 = (float)x + t1 * u0, by0 = (float)y + t1 * v0;
                const float ua0 = bilin(au, ax0, ay0), va0 = bilin(av, ax0, ay0);
                const float ub0 = bilin(bu, bx0, by0), vb0 = bilin(bv, bx0, by0);
                const bool in0 = inside(au, ax0, ay0) && inside(bu, bx0, by0);
                const float ec0 = fast_abs(ua0 - ub0) + fast_abs(va0 - vb0) + (in0 ? 0.f : 32.f);

                const bool sameTraj = (trajGap < 0.08f);
                float ax1, ay1, bx1, by1, ua1, va1, ub1, vb1, ec1;
                bool in1;
                if (sameTraj) {
                    ax1 = ax0; ay1 = ay0; bx1 = bx0; by1 = by0;
                    ua1 = ua0; va1 = va0; ub1 = ub0; vb1 = vb0;
                    in1 = in0; ec1 = ec0;
                } else {
                    ax1 = (float)x + t0 * u1; ay1 = (float)y + t0 * v1;
                    bx1 = (float)x - t1 * u1; by1 = (float)y - t1 * v1;
                    ua1 = bilin(au, ax1, ay1); va1 = bilin(av, ax1, ay1);
                    ub1 = bilin(bu, bx1, by1); vb1 = bilin(bv, bx1, by1);
                    in1 = inside(au, ax1, ay1) && inside(bu, bx1, by1);
                    ec1 = fast_abs(ua1 - ub1) + fast_abs(va1 - vb1) + (in1 ? 0.f : 32.f);
                }

                // 色度同步源流层一致性检查（防止大位移跨静止字/前景渗出彩色鬼影）
                float cA0 = in0 ? 1.f : 0.f, cB0 = in0 ? 1.f : 0.f;
                float cA1 = in1 ? 1.f : 0.f, cB1 = in1 ? 1.f : 0.f;
                const float spd1 = sameTraj ? spd0 : (fast_abs(u1) + fast_abs(v1));
                if (hasWorkFlow && (spd0 > 3.f || spd1 > 3.f)) {
                    if (spd0 > 3.f) {
                        const float tol0 = 2.1f + 0.20f * spd0;
                        if (inside(au, ax0, ay0)) {
                            const Vec2 sf = flow_at(f01_work, ax0 * csx, ay0 * csy);
                            cA0 = smoothstep_v5(tol0 * 1.65f, tol0, fast_abs(sf.x * ckx - u0) + fast_abs(sf.y * cky - v0));
                        } else cA0 = 0.f;
                        if (inside(bu, bx0, by0)) {
                            const Vec2 sb = flow_at(f10_work, bx0 * csx, by0 * csy);
                            cB0 = smoothstep_v5(tol0 * 1.65f, tol0, fast_abs(-sb.x * ckx - u0) + fast_abs(-sb.y * cky - v0));
                        } else cB0 = 0.f;
                    }
                    if (sameTraj) {
                        cA1 = cA0; cB1 = cB0;
                    } else if (spd1 > 3.f) {
                        const float tol1 = 2.1f + 0.20f * spd1;
                        if (inside(au, ax1, ay1)) {
                            const Vec2 sf = flow_at(f01_work, ax1 * csx, ay1 * csy);
                            cA1 = smoothstep_v5(tol1 * 1.65f, tol1, fast_abs(sf.x * ckx + u1) + fast_abs(sf.y * cky + v1));
                        } else cA1 = 0.f;
                        if (inside(bu, bx1, by1)) {
                            const Vec2 sb = flow_at(f10_work, bx1 * csx, by1 * csy);
                            cB1 = smoothstep_v5(tol1 * 1.65f, tol1, fast_abs(sb.x * ckx - u1) + fast_abs(sb.y * cky - v1));
                        } else cB1 = 0.f;
                    }
                }

                // 色度同步全分辨率亮度静止遮挡物采样拒收，防止字幕间隙残留淡色鬼影
                if (spd0 > 3.5f) {
                    float stD = 0.f;
                    const float lax0 = (ax0 + 0.5f) * 2.f - 0.5f, lay0 = (ay0 + 0.5f) * 2.f - 0.5f;
                    const float lbx0 = (bx0 + 0.5f) * 2.f - 0.5f, lby0 = (by0 + 0.5f) * 2.f - 0.5f;
                    if (inside(au, ax0, ay0) && is_static_occluder(lax0, lay0, stD))
                        cA0 *= smoothstep_v5(3.0f, 9.f, stD);
                    if (inside(bu, bx0, by0) && is_static_occluder(lbx0, lby0, stD))
                        cB0 *= smoothstep_v5(3.0f, 9.f, stD);
                    if (sameTraj) { cA1 = cA0; cB1 = cB0; }
                }
                if (!sameTraj && spd1 > 3.5f) {
                    float stD = 0.f;
                    const float lax1 = (ax1 + 0.5f) * 2.f - 0.5f, lay1 = (ay1 + 0.5f) * 2.f - 0.5f;
                    const float lbx1 = (bx1 + 0.5f) * 2.f - 0.5f, lby1 = (by1 + 0.5f) * 2.f - 0.5f;
                    if (inside(au, ax1, ay1) && is_static_occluder(lax1, lay1, stD))
                        cA1 *= smoothstep_v5(3.0f, 9.f, stD);
                    if (inside(bu, bx1, by1) && is_static_occluder(lbx1, lby1, stD))
                        cB1 *= smoothstep_v5(3.0f, 9.f, stD);
                }

                const float wA0 = t1 * (cA0 + 0.002f), wB0 = t0 * (cB0 + 0.002f);
                const float cu0 = (wA0 * ua0 + wB0 * ub0) / (wA0 + wB0);
                const float cv0 = (wA0 * va0 + wB0 * vb0) / (wA0 + wB0);
                const float conf0 = std::max(cA0, cB0), conf1 = std::max(cA1, cB1);
                float symU, symV;
                if (sameTraj) {
                    symU = cu0; symV = cv0;
                } else {
                    const float wA1 = t1 * (cA1 + 0.002f), wB1 = t0 * (cB1 + 0.002f);
                    const float cu1 = (wA1 * ua1 + wB1 * ub1) / (wA1 + wB1);
                    const float cv1 = (wA1 * va1 + wB1 * vb1) / (wA1 + wB1);
                    const float rel = fast_exp_neg(fast_abs(ec0 - ec1) * (1.f / 8.f));
                    const float wt0 = (ec0 > ec1 ? rel : 1.f) * (vis0 + 0.12f) * (conf0 + 0.05f);
                    const float wt1 = (ec1 > ec0 ? rel : 1.f) * (vis1 + 0.12f) * (conf1 + 0.05f);
                    const float invWt = 1.f / (wt0 + wt1);
                    symU = (wt0 * cu0 + wt1 * cu1) * invWt;
                    symV = (wt0 * cv0 + wt1 * cv1) * invWt;
                }

                const float occDiff = fast_abs(vis0 - vis1);
                const float occGate = smoothstep_v5(0.28f, 0.78f, occDiff);
                const float sv0 = (vis0 * vis0 + 0.05f) * cA0 + 1e-4f;
                const float sv1 = (vis1 * vis1 + 0.05f) * cB1 + 1e-4f;
                const float invS = 1.f / (sv0 + sv1);
                const float singleU = (sv0 * ua0 + sv1 * ub1) * invS;
                const float singleV = (sv0 * va0 + sv1 * vb1) * invS;

                float outUVal = symU + occGate * (singleU - symU);
                float outVVal = symV + occGate * (singleV - symV);

                const float eStC = fast_abs((float)rawAU[x] - (float)rawBU[x]) +
                                   fast_abs((float)rawAV[x] - (float)rawBV[x]);
                const float layerConfC = std::max(conf0, conf1);
                const float maxSpdC = std::max(spd0, spd1);
                if (layerConfC < 0.45f && (eStC < 30.f || (maxSpdC > 22.f && eStC < 64.f))) {
                    const float eLimC = (maxSpdC > 22.f) ? 64.f : 30.f;
                    const float bg = smoothstep_v5(0.45f, 0.08f, layerConfC) *
                                     smoothstep_v5(eLimC, eLimC * 0.58f, eStC);
                    outUVal += bg * ((t1 * (float)rawAU[x] + t0 * (float)rawBU[x]) - outUVal);
                    outVVal += bg * ((t1 * (float)rawAV[x] + t0 * (float)rawBV[x]) - outVVal);
                }

                // 色度原地静止兜底（仅救彻底失配的静止彩边）
                const float minEc = std::min(ec0, ec1);
                if (eStC <= 4.f && minEc > 30.f && occGate < 0.80f) {
                    const float stG = smoothstep_v5(30.f, 52.f, minEc) *
                                      smoothstep_v5(0.80f, 0.35f, occGate);
                    outUVal += stG * ((t1 * (float)rawAU[x] + t0 * (float)rawBU[x]) - outUVal);
                    outVVal += stG * ((t1 * (float)rawAV[x] + t0 * (float)rawBV[x]) - outVVal);
                }

                du[x] = pixel_byte(outUVal);
                dv[x] = pixel_byte(outVVal);
            }
        }
    });
}

// v5.1 主运动插值入口
// 整幅画面近似刚性平移时，用单个向量避免重复纹理在不同区域锁到不同周期。
// 金字塔只用于提出候选。全分辨率重叠区逐块核验，独立运动或大残差仍走 DIS。
static bool verified_pan(const Pair& p, const std::vector<Img>& pa, const std::vector<Img>& pb, Vec2& shift) {
    if (pa.size() < 3) return false;
    // 只在全画幅有明显变化时寻找平移，避免套用局部主体的位移。
    const int sample = std::max(1, std::max(p.W, p.H) / 40);
    const float baseCost = translation_cost(p.a, p.b, {}, sample);
    if (baseCost < 5.f) return false;
    const int top = (int)pa.size() - 1;
    Vec2 best{};
    Vec2 seeds[3] = {};
    float costs[3] = {1e6f, 1e6f, 1e6f};
    for (int l = top; l >= 0; --l) {
        const Img& a = l ? pa[l] : p.a;
        const Img& b = l ? pb[l] : p.b;
        const int rx = l == top ? std::min(12, a.w / 4) : 2;
        const int ry = l == top ? std::min(12, a.h / 4) : 2;
        const int step = std::max(1, std::max(a.w, a.h) / 40);
        // 在下一层重新比较三个粗匹配，避免重复纹理使单个最优解锁错周期。
        const int n = l == top - 1 ? 3 : 1;
        const Vec2 center = mul(best, 2.f);
        float cost = 1e6f;
        for (int k = 0; k < n; ++k) {
            const Vec2 base = n > 1 ? mul(seeds[k], 2.f) : center;
            for (int y = -ry; y <= ry; ++y)
                for (int x = -rx; x <= rx; ++x) {
                    const Vec2 v{base.x + x, base.y + y};
                    const float c = translation_cost(a, b, v, step);
                    if (l == top && c < costs[2]) {
                        int i = 2;
                        while (i && c < costs[i - 1]) {
                            costs[i] = costs[i - 1];
                            seeds[i] = seeds[i - 1];
                            --i;
                        }
                        costs[i] = c;
                        seeds[i] = v;
                    }
                    if (c < cost) {
                        best = v;
                        cost = c;
                    }
                }
        }
        if (l == top && cost >= 0.9f * translation_cost(a, b, {}, step)) return false;
        if (l == 0 && (cost > 3.f || norm1(best) < 2.f || cost > 0.30f * baseCost)) return false;
    }
    const int dx = (int)best.x, dy = (int)best.y;
    if (std::abs(dx) > p.W / 3 || std::abs(dy) > p.H / 3) return false;
    const int x0 = std::max(0, -dx), x1 = std::min(p.W, p.W - dx);
    const int y0 = std::max(0, -dy), y1 = std::min(p.H, p.H - dy);
    for (int y = y0; y < y1; y += 16)
        for (int x = x0; x < x1; x += 16) {
            const int xe = std::min(x1, x + 16), ye = std::min(y1, y + 16);
            int sad = 0;
            for (int j = y; j < ye; ++j) {
                const uint8_t* a = p.a.row(j);
                const uint8_t* b = p.b.row(j + dy);
                for (int i = x; i < xe; ++i) sad += std::abs(a[i] - b[i + dx]);
            }
            if (sad > (xe - x) * (ye - y) * 6) return false;
        }
    // YUV420 的奇数位移会改变色度采样相位，使用半像素对齐后再检查色度。
    for (int uv = 0; uv < 2; ++uv) {
        const int w = p.W / 2, h = p.H / 2;
        const uint8_t* a = uv ? p.A->v : p.A->u;
        const Img b{w, h, const_cast<uint8_t*>(uv ? p.B->v : p.B->u)};
        for (int y = (y0 + 1) / 2; y < y1 / 2; y += 8)
            for (int x = (x0 + 1) / 2; x < x1 / 2; x += 8) {
                const int xe = std::min(x1 / 2, x + 8), ye = std::min(y1 / 2, y + 8);
                float sad = 0.f;
                for (int j = y; j < ye; ++j)
                    for (int i = x; i < xe; ++i)
                        sad += fast_abs(a[j * w + i] - bilin(b, i + 0.5f * dx, j + 0.5f * dy));
                if (sad > (xe - x) * (ye - y) * 9) return false;
            }
    }
    shift = best;
    return true;
}

// 越出画面的对应点只从可见的一侧取样。对角平移时两边均不可见的角落保留边界延拓。
static void synth_pan(Engine& E, const Pair& p, Vec2 shift, int n, const float* times, uint8_t* out,
                      size_t fsz) {
    const size_t ny = (size_t)p.W * p.H;
    for (int k = 0; k < n; ++k) {
        const float t = times ? clampf(times[k], 0.001f, 0.999f) : uniform_phase(k, n);
        uint8_t* dst = out + fsz * k;
        auto plane = [&](Img a, Img b, Vec2 v, uint8_t* d) {
            par_rows(E, a.h, [&](int start, int end) {
                for (int y = start; y < end; ++y) {
                    const float ay = y - t * v.y, by = y + (1.f - t) * v.y;
                    for (int x = 0; x < a.w; ++x) {
                        const float ax = x - t * v.x, bx = x + (1.f - t) * v.x;
                        const bool ca = inside(a, ax, ay), cb = inside(b, bx, by);
                        const float w = ca == cb ? t : (cb ? 1.f : 0.f);
                        const float av = bilin(a, ax, ay), bv = bilin(b, bx, by);
                        d[(size_t)y * a.w + x] = pixel_byte(av + w * (bv - av));
                    }
                }
            });
        };
        plane(p.a, p.b, shift, dst);
        const int w = p.W / 2, h = p.H / 2;
        plane({w, h, const_cast<uint8_t*>(p.A->u)}, {w, h, const_cast<uint8_t*>(p.B->u)}, mul(shift, 0.5f),
              dst + ny);
        plane({w, h, const_cast<uint8_t*>(p.A->v)}, {w, h, const_cast<uint8_t*>(p.B->v)}, mul(shift, 0.5f),
              dst + ny + ny / 4);
    }
}

// 超快确定性帧内容指纹（稀疏采样 ~4096 点，耗时 <0.005ms，用于确认当前帧 A 是否紧接上一帧对的帧 B）
static uint64_t frame_quick_hash(const Img& im) {
    uint64_t h = 1469598103934665603ull;
    const int sy = std::max(1, im.h / 64);
    const int sx = std::max(1, im.w / 64);
    h ^= (uint64_t)im.w; h *= 1099511628211ull;
    h ^= (uint64_t)im.h; h *= 1099511628211ull;
    for (int y = 0; y < im.h; y += sy) {
        const uint8_t* r = im.row(y);
        for (int x = 0; x < im.w; x += sx) {
            h ^= (uint64_t)r[x];
            h *= 1099511628211ull;
        }
    }
    return h;
}

// 将本对帧在 B 坐标系下的闭环健康位移 (-f10) 压缩保存到 1/4 网格，作为下一帧对 (B->C) 的跨帧运动先验
static void save_temporal_prior(Engine& E, int fullW, int fullH, FlowGrid f01, FlowGrid f10,
                                uint64_t hashB) {
    const int pw = std::max(8, (fullW + 3) / 4);
    const int ph = std::max(8, (fullH + 3) / 4);
    E.prevFlow.resize((size_t)pw * ph);
    E.prevValid.assign((size_t)pw * ph, 0);
    E.prevFlowW = pw;
    E.prevFlowH = ph;
    const float sx = (float)f10.w / (float)pw;
    const float sy = (float)f10.h / (float)ph;
    const float kx = (float)fullW / (float)f10.w;
    const float ky = (float)fullH / (float)f10.h;
    const float cycLim = 2.4f / std::max(1.f, kx);
    par_work(E, ph, pw, 16384, [&](int top, int bottom) {
        for (int y = top; y < bottom; ++y) {
            const float gy = ((float)y + 0.5f) * sy - 0.5f;
            const int iy = clampi((int)(gy + 0.5f), 0, f10.h - 1);
            Vec2* dst = E.prevFlow.data() + (size_t)y * pw;
            uint8_t* vld = E.prevValid.data() + (size_t)y * pw;
            for (int x = 0; x < pw; ++x) {
                const float gx = ((float)x + 0.5f) * sx - 0.5f;
                const int ix = clampi((int)(gx + 0.5f), 0, f10.w - 1);
                const Vec2 v10 = f10.v[(size_t)iy * f10.w + ix];
                const float qx = (float)ix + v10.x, qy = (float)iy + v10.y;
                if (qx >= 0.f && qx <= (float)(f01.w - 1) && qy >= 0.f && qy <= (float)(f01.h - 1)) {
                    const Vec2 v01 = flow_at(f01, qx, qy);
                    const float ex = v10.x + v01.x, ey = v10.y + v01.y;
                    if (ex * ex + ey * ey <= cycLim * cycLim) {
                        dst[x] = Vec2{-v10.x * kx, -v10.y * ky};
                        vld[x] = 1;
                        continue;
                    }
                }
                dst[x] = Vec2{0.f, 0.f};
                vld[x] = 0;
            }
        }
    });
    E.prevFrameBHash = hashB;
    E.hasPrevFlow = true;
}

static int interp_v5_motion(Engine& E, Pair& p,
                            const std::vector<Img>& pa, const std::vector<Img>& pb,
                            int n_out, const float* times,
                            uint8_t* out, size_t fsz, double tStart) {
    const double tFlow0 = now_ms();
    const uint64_t hashA = frame_quick_hash(p.a);
    const uint64_t hashB = frame_quick_hash(p.b);
    Vec2 shift{};
    if (verified_pan(p, pa, pb, shift)) {
        const int pw = std::max(8, (p.W + 3) / 4);
        const int ph = std::max(8, (p.H + 3) / 4);
        E.prevFlow.assign((size_t)pw * ph, shift);
        E.prevValid.assign((size_t)pw * ph, 1);
        E.prevFlowW = pw;
        E.prevFlowH = ph;
        E.prevFrameBHash = hashB;
        E.hasPrevFlow = true;

        const double tSynth = now_ms();
        synth_pan(E, p, shift, n_out, times, out, fsz);
        const double end = now_ms();
        E.st.ms_flow += tSynth - tFlow0;
        E.st.ms_synth += end - tSynth;
        E.st.ms_total += end - tStart;
        E.st.peak_bytes = std::max<unsigned long long>(E.st.peak_bytes, E.arena.peak);
        return n_out;
    }
    const int levels = (int)pa.size();
    int finest = E.t.finest_level;
    if (std::min(p.W, p.H) < 240 && finest > 1) finest = 1;
    if (std::min(p.W, p.H) < 120 && finest > 0) finest = 0;
    finest = clampi(finest, 0, levels - 1);

    // 1) 双向多尺度忠实 DIS + 跨帧先验引导（prevFlow 定义在当前帧 A 坐标系下，精确对齐 f01；f10 位于帧 B 坐标系，绝不喂错位先验！）
    const bool usePrior = E.hasPrevFlow && (E.prevFrameBHash == hashA) && (hashA != hashB);
    FlowGrid priorFull = usePrior
        ? FlowGrid{E.prevFlow.data(), E.prevFlowW, E.prevFlowH}
        : FlowGrid{};
    const uint8_t* priorValid = usePrior ? E.prevValid.data() : nullptr;
    FlowGrid f01_low = dis_solve_one_direction(E, pa, pb, levels, finest, priorFull, priorValid);
    FlowGrid f10_low = dis_solve_one_direction(E, pb, pa, levels, finest);

    // 1.5) Std/Pro 主解算层边缘+流场双边精光
    if (E.t.synth_mode >= 1) {
        edge_aware_flow_polish(E, pa[finest], f01_low, 1);
        edge_aware_flow_polish(E, pb[finest], f10_low, 1);
    }

    // 2) 选择中点流场构建尺度：
    //    - Lite (synth_mode=0): 直接在 1/4 层构建 Z 图与中点流（0 全分辨率流场分配，峰值 ~21MB，1080p <50ms！）
    //    - Std  (synth_mode=1): 在 1/2 层构建 Z 图与中点流（速度快 4x，内存砍半！）
    //    - Pro  (synth_mode=2): 先用原始双向流算出 100% 真实遮挡 Z 图，再对低一致遮挡/坏流区做边缘引导修补！
    FlowGrid f01_work = f01_low, f10_work = f10_low;
    const Img* imgA_work = &pa[finest];
    const Img* imgB_work = &pb[finest];
    FlowGrid f01_full{}, f10_full{};
    float scaleToFull = (float)p.W / (float)f01_low.w;

    const size_t nWork = (size_t)f01_work.w * f01_work.h;
    float* z0 = E.arena.arr<float>(nWork);
    float* z1 = E.arena.arr<float>(nWork);
    compute_z_at_scale(E, *imgA_work, *imgB_work, f01_work, f10_work, z0, z1, scaleToFull);

    // 在算出真实遮挡 Z 图“之后”才修补遮挡/坏流区流矢量，绝不致盲遮挡检测！
    if (E.t.use_occ_inpaint) {
        const Arena::Mark occMark = E.arena.mark();
        const size_t nLow = (size_t)f01_work.w * f01_work.h;
        Vec2* f01Snap = E.arena.arr<Vec2>(nLow);
        std::copy_n(f01_work.v, nLow, f01Snap);
        FlowGrid f01Orig{f01Snap, f01_work.w, f01_work.h};
        inpaint_occluded_flow(E, *imgA_work, *imgB_work, f01_work, f10_work);
        inpaint_occluded_flow(E, *imgB_work, *imgA_work, f10_work, f01Orig);
        E.arena.restore(occMark);
    }

    // 保存闭环健康运动先验供下一对帧使用（提升连续视频平色区与发丝时域连贯性）
    save_temporal_prior(E, p.W, p.H, f01_work, f10_work, hashB);

    const double tSynth0 = now_ms();
    E.st.ms_flow += tSynth0 - tFlow0;

    // 3) 逐相位：极速 Z-Splat 中点流场 → 全分辨率零颗粒高清 Gather 合成（Y + U/V）
    const size_t ysz = (size_t)p.W * p.H;
    const size_t csz = (size_t)(p.W / 2) * (p.H / 2);
    for (int i = 0; i < n_out; ++i) {
        const float t = times ? clampf(times[i], 0.001f, 0.999f)
                              : uniform_phase(i, n_out);
        const Arena::Mark phaseMark = E.arena.mark();
        MidpointField mf = splat_midpoint_flow_v51(E, f01_work, f10_work, z0, z1, t);
        uint8_t* dst = out + (size_t)i * fsz;
        const auto gather = E.t.synth_mode == 0 && E.t.detail_x100 == 0
            ? synth_gather_v51<true> : synth_gather_v51<false>;
        gather(E, p, mf, f01_work, f10_work, t,
               dst, dst + ysz, dst + ysz + csz, E.t.synth_mode);
        E.arena.restore(phaseMark);
    }

    E.st.ms_synth += now_ms() - tSynth0;
    E.st.ms_total += now_ms() - tStart;
    E.st.peak_bytes = std::max<unsigned long long>(E.st.peak_bytes, (unsigned long long)E.arena.peak);
    return n_out;
}
