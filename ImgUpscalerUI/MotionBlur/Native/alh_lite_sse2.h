// Desktop Lite gather, four adjacent luma or chroma pixels per register.
// Included in namespace alh after MidpointField. GNU vector arithmetic on
// __m128 needs only the x86-64 baseline (SSE2). Keep the scalar path for edges
// and rare guards so every Y/U/V byte stays identical to the reference loop.
#if defined(__SSE2__) && defined(__GNUC__)
namespace lite4 {

static inline __m128 splat(float x) { return _mm_set1_ps(x); }
static inline __m128 abs4(__m128 x) { return _mm_andnot_ps(splat(-0.f), x); }
static inline __m128 choose(__m128 mask, __m128 a, __m128 b) {
    return _mm_or_ps(_mm_and_ps(mask, a), _mm_andnot_ps(mask, b));
}
static inline __m128 smooth(__m128 lo, __m128 hi, __m128 value) {
    const __m128 t = _mm_min_ps(splat(1), _mm_max_ps(splat(0), (value - lo) / (hi - lo)));
    return t * t * (splat(3) - splat(2) * t);
}
static inline __m128 exp_neg(__m128 x) {
    const __m128 t = x * splat(16);
    const __m128i i = _mm_cvttps_epi32(_mm_min_ps(t, splat(255)));
    const __m128 f = t - _mm_cvtepi32_ps(i);
    int j[4];
    _mm_storeu_si128((__m128i*)j, i);
    const auto read = [&](int d) {
        return _mm_setr_ps(s_exp_lut[j[0]+d], s_exp_lut[j[1]+d],
                           s_exp_lut[j[2]+d], s_exp_lut[j[3]+d]);
    };
    return _mm_and_ps(_mm_cmplt_ps(x, splat(16)), read(0) * (splat(1) - f) + read(1) * f);
}

// Ordered bounds check that rejects NaN and Inf as well as out-of-range coords.
static inline bool all_in_range(__m128 x, __m128 y, float maxX, float maxY) {
    const __m128 zero = splat(0);
    const __m128 ok = _mm_and_ps(
        _mm_and_ps(_mm_cmpge_ps(x, zero), _mm_cmplt_ps(x, splat(maxX))),
        _mm_and_ps(_mm_cmpge_ps(y, zero), _mm_cmplt_ps(y, splat(maxY))));
    return _mm_movemask_ps(ok) == 15;
}

// For an interior warp both image and source flow have two valid neighbours
// along each axis. All coordinates and strides fit signed 16-bit lanes
// (ALH_MAX_DIM = 16384 < 32767). The multiply-add produces 32-bit offsets
// even for images larger than 16 MP (ALH_MAX_PIXELS = 64 MP < INT32_MAX).
struct Footprint {
    int offsets[4];
    __m128 fx, fy;
    Footprint(__m128 x, __m128 y, int stride) {
        const __m128i ix = _mm_cvttps_epi32(x), iy = _mm_cvttps_epi32(y);
        fx = x - _mm_cvtepi32_ps(ix);
        fy = y - _mm_cvtepi32_ps(iy);
        const __m128i xy = _mm_packs_epi32(_mm_unpacklo_epi32(ix, iy), _mm_unpackhi_epi32(ix, iy));
        _mm_storeu_si128((__m128i*)offsets, _mm_madd_epi16(xy, _mm_set1_epi32((stride << 16) | 1)));
    }

    __m128 sample(const Img& im, __m128* snapped = nullptr) const {
        const auto row = [&](const uint8_t* p, __m128& a) {
            auto pair = [&](int i) {
                uint16_t bytes;
                memcpy(&bytes, p + offsets[i], sizeof bytes);
                return (int)bytes;
            };
            const __m128i ab = _mm_setr_epi32(pair(0), pair(1), pair(2), pair(3));
            a = _mm_cvtepi32_ps(_mm_and_si128(ab, _mm_set1_epi32(255)));
            const __m128 b = _mm_cvtepi32_ps(_mm_srli_epi32(ab, 8));
            return a * (splat(1) - fx) + b * fx;
        };
        __m128 p00, p01;
        const __m128 bl = row(im.p, p00) * (splat(1) - fy) + row(im.p + im.w, p01) * fy;
        // adaptive_crisp_sample snaps near integers. Occlusion compares the
        // original bilinear samples instead, even this close to a grid point.
        if (snapped) *snapped = choose(_mm_cmplt_ps(_mm_max_ps(fx, fy), splat(1e-3f)), p00, bl);
        return bl;
    }

    void flow(FlowGrid grid, __m128& u, __m128& v) const {
        const auto row = [&](const Vec2* p, __m128& dx, __m128& dy) {
            auto pair = [&](int i) {
                __m128 xy;
                memcpy(&xy, p + offsets[i], sizeof xy);
                return xy;
            };
            __m128 x0 = pair(0), y0 = pair(1), x1 = pair(2), y1 = pair(3);
            _MM_TRANSPOSE4_PS(x0, y0, x1, y1);
            dx = x0 + (x1 - x0) * fx;
            dy = y0 + (y1 - y0) * fx;
        };
        __m128 x0, y0, x1, y1;
        row(grid.v, x0, y0);
        row(grid.v + grid.w, x1, y1);
        u = x0 + (x1 - x0) * fy;
        v = y0 + (y1 - y0) * fy;
    }
};

static inline __m128 read4(const uint8_t* src) {
    int bytes;
    memcpy(&bytes, src, sizeof bytes);
    const __m128i z = _mm_setzero_si128();
    return _mm_cvtepi32_ps(_mm_unpacklo_epi16(_mm_unpacklo_epi8(_mm_cvtsi32_si128(bytes), z), z));
}
static inline void write4(uint8_t* dst, __m128 value) {
    const __m128i q = _mm_cvttps_epi32(value + splat(0.5f));
    const __m128i words = _mm_packs_epi32(q, q);
    int bytes = _mm_cvtsi128_si32(_mm_packus_epi16(words, words));
    memcpy(dst, &bytes, sizeof bytes);
}

// Compute bilinear midpoint weights and interpolated flow/visibility for four
// consecutive pixels on any grid ratio (exact match to the scalar formula).
static inline void interp_midpoint(const MidpointField& mf,
                                   size_t mr0, size_t mr1, float ay,
                                   int x, float sx, float kx, float ky,
                                   __m128& u0, __m128& v0, __m128& u1, __m128& v1,
                                   __m128& vis0, __m128& vis1) {
    const __m128 one = splat(1), zero = splat(0);
    const __m128 X = splat((float)x) + _mm_setr_ps(0, 1, 2, 3);
    const __m128 lx = (X + splat(0.5f)) * splat(sx) - splat(0.5f);
    const __m128i lx0i = _mm_cvttps_epi32(lx);
    int x0[4], x1[4];
    _mm_storeu_si128((__m128i*)x0, lx0i);
    for (int i = 0; i < 4; ++i) {
        const int c = x0[i] < 0 ? 0 : (x0[i] > mf.w - 1 ? mf.w - 1 : x0[i]);
        x0[i] = c;
        x1[i] = c + 1 < mf.w ? c + 1 : mf.w - 1;
    }
    const __m128 lx0f = _mm_cvtepi32_ps(_mm_loadu_si128((const __m128i*)x0));
    const __m128 ax = _mm_min_ps(one, _mm_max_ps(zero, lx - lx0f));
    const __m128 w00 = (one - ax) * splat(1.f - ay), w10 = ax * splat(1.f - ay);
    const __m128 w01 = (one - ax) * splat(ay),       w11 = ax * splat(ay);

    if (x0[0] == x0[3] && x1[0] == x0[0] + 1) {
        const size_t top = mr0 + (size_t)x0[0];
        const size_t bot = mr1 + (size_t)x0[0];
        const auto mix = [&](auto get) {
            return w00 * splat(get(top)) + w10 * splat(get(top + 1))
                 + w01 * splat(get(bot)) + w11 * splat(get(bot + 1));
        };
        u0 = mix([&](size_t k) { return mf.ft0[k].x; }) * splat(kx);
        v0 = mix([&](size_t k) { return mf.ft0[k].y; }) * splat(ky);
        u1 = mix([&](size_t k) { return mf.ft1[k].x; }) * splat(kx);
        v1 = mix([&](size_t k) { return mf.ft1[k].y; }) * splat(ky);
        vis0 = mix([&](size_t k) { return mf.vis0[k]; });
        vis1 = mix([&](size_t k) { return mf.vis1[k]; });
    } else {
        const auto mix = [&](auto get) {
            const __m128 a00 = _mm_setr_ps(get(mr0 + x0[0]), get(mr0 + x0[1]), get(mr0 + x0[2]), get(mr0 + x0[3]));
            const __m128 a10 = _mm_setr_ps(get(mr0 + x1[0]), get(mr0 + x1[1]), get(mr0 + x1[2]), get(mr0 + x1[3]));
            const __m128 a01 = _mm_setr_ps(get(mr1 + x0[0]), get(mr1 + x0[1]), get(mr1 + x0[2]), get(mr1 + x0[3]));
            const __m128 a11 = _mm_setr_ps(get(mr1 + x1[0]), get(mr1 + x1[1]), get(mr1 + x1[2]), get(mr1 + x1[3]));
            return w00 * a00 + w10 * a10 + w01 * a01 + w11 * a11;
        };
        u0 = mix([&](size_t k) { return mf.ft0[k].x; }) * splat(kx);
        v0 = mix([&](size_t k) { return mf.ft0[k].y; }) * splat(ky);
        u1 = mix([&](size_t k) { return mf.ft1[k].x; }) * splat(kx);
        v1 = mix([&](size_t k) { return mf.ft1[k].y; }) * splat(ky);
        vis0 = mix([&](size_t k) { return mf.vis0[k]; });
        vis1 = mix([&](size_t k) { return mf.vis1[k]; });
    }
}

// Return a bit mask of pixels that still require scalar processing. In
// particular, reuse the existing high-contrast overlay and neighbourhood
// guards without approximating the decision or touching a neighbouring row.
template<bool Aligned4, class StaticStructure>
static int gather(const Pair& p, const MidpointField& mf, FlowGrid f01, FlowGrid f10,
                  size_t mr0, size_t mr1, float ay, int x, int y, float t,
                  float sx, float sy, float kx, float ky,
                  const uint8_t* a, const uint8_t* b, uint8_t* dst,
                  const StaticStructure& isStatic) {
    const __m128 one = splat(1), t0 = splat(t), t1 = splat(1.f - t);
    __m128 u0, v0, u1, v1, vis0, vis1;
    if constexpr (Aligned4) {
        // With sx=1/4, groups starting at x=4k+2 share one grid cell.
        const size_t top = mr0 + (size_t)(x / 4);
        const size_t bottom = mr1 + (size_t)(x / 4);
        const __m128 ax = _mm_setr_ps(.125f, .375f, .625f, .875f);
        const __m128 w00 = (one - ax) * splat(1.f - ay), w10 = ax * splat(1.f - ay);
        const __m128 w01 = (one - ax) * splat(ay),       w11 = ax * splat(ay);
        const auto mix = [&](auto get) {
            return w00 * splat(get(top)) + w10 * splat(get(top + 1))
                 + w01 * splat(get(bottom)) + w11 * splat(get(bottom + 1));
        };
        u0 = mix([&](size_t k) { return mf.ft0[k].x; }) * splat(4);
        v0 = mix([&](size_t k) { return mf.ft0[k].y; }) * splat(4);
        u1 = mix([&](size_t k) { return mf.ft1[k].x; }) * splat(4);
        v1 = mix([&](size_t k) { return mf.ft1[k].y; }) * splat(4);
        vis0 = mix([&](size_t k) { return mf.vis0[k]; });
        vis1 = mix([&](size_t k) { return mf.vis1[k]; });
    } else {
        interp_midpoint(mf, mr0, mr1, ay, x, sx, kx, ky, u0, v0, u1, v1, vis0, vis1);
    }

    const __m128 rawA = read4(a), rawB = read4(b), still = t1 * rawA + t0 * rawB;
    const __m128 speed = abs4(u0) + abs4(v0);
    const __m128 gap = abs4(u0 + u1) + abs4(v0 + v1);
    const __m128 stationary = _mm_and_ps(_mm_cmplt_ps(speed, splat(.01f)), _mm_cmplt_ps(gap, splat(.02f)));
    if (_mm_movemask_ps(stationary) == 15) { write4(dst, still); return 0; }

    const float maxX = (float)p.W - 4.f, maxY = (float)p.H - 4.f;
    const float fmaxX = (float)f01.w - 1.f, fmaxY = (float)f01.h - 1.f;
    const __m128 fsx = splat(Aligned4 ? .25f : sx);
    const __m128 fsy = splat(Aligned4 ? .25f : sy);
    const __m128 fkx = splat(Aligned4 ? 4.f : kx);
    const __m128 fky = splat(Aligned4 ? 4.f : ky);
    const __m128 X = splat((float)x) + _mm_setr_ps(0, 1, 2, 3), Y = splat((float)y);
    struct Track { __m128 a, b, error, ca, cb, color, conf; };
    const auto project = [&](Track& r, __m128 u, __m128 v, __m128 spd) {
        const __m128 xa = X - t0 * u, ya = Y - t0 * v, xb = X + t1 * u, yb = Y + t1 * v;
        if (!all_in_range(xa, ya, maxX, maxY) || !all_in_range(xb, yb, maxX, maxY)) return false;
        const Footprint pa(xa, ya, p.W), pb(xb, yb, p.W);
        const __m128 la = pa.sample(p.a, &r.a), lb = pb.sample(p.b, &r.b);
        r.error = abs4(r.a - r.b);
        r.ca = r.cb = one;
        const __m128 check = _mm_cmpgt_ps(spd, splat(6));
        if (_mm_movemask_ps(check)) {
            const __m128 fxa = xa * fsx, fya = ya * fsy, fxb = xb * fsx, fyb = yb * fsy;
            if (!all_in_range(fxa, fya, fmaxX, fmaxY) || !all_in_range(fxb, fyb, fmaxX, fmaxY))
                return false;
            const __m128 tol = splat(4.2f) + splat(.20f) * spd;
            const auto confidence = [&](FlowGrid grid, __m128 fx, __m128 fy, __m128 scX, __m128 scY) {
                __m128 dx, dy;
                Footprint(fx, fy, grid.w).flow(grid, dx, dy);
                const __m128 err = abs4(dx * scX - u) + abs4(dy * scY - v);
                return choose(check, smooth(tol * splat(1.65f), tol, err), one);
            };
            r.ca = confidence(f01, fxa, fya, fkx, fky);
            r.cb = confidence(f10, fxb, fyb, _mm_xor_ps(splat(-0.f), fkx), _mm_xor_ps(splat(-0.f), fky));
            const __m128 reject = _mm_and_ps(_mm_cmpgt_ps(spd, splat(7)),
                _mm_or_ps(_mm_cmpgt_ps(r.error, splat(5)), _mm_cmpgt_ps(spd, splat(28))));
            if (_mm_movemask_ps(reject)) {
                const auto guard = [&](const Footprint& q, const Img& other, __m128 luma,
                                       __m128 qx, __m128 qy, __m128& c) {
                    const __m128 d = abs4(luma - q.sample(other));
                    const int mask = _mm_movemask_ps(_mm_and_ps(reject, _mm_cmplt_ps(d, splat(9))));
                    for (int i = 0; i < 4; ++i)
                        if ((mask & (1 << i)) && isStatic((int)(qx[i] + .5f), (int)(qy[i] + .5f)))
                            c[i] *= smoothstep_v5(3.f, 9.f, d[i]);
                };
                guard(pa, p.b, la, xa, ya, r.ca);
                guard(pb, p.a, lb, xb, yb, r.cb);
            }
        }
        const __m128 wa = t1 * (r.ca + splat(.002f)), wb = t0 * (r.cb + splat(.002f));
        r.color = (wa * r.a + wb * r.b) / (wa + wb);
        r.conf = _mm_max_ps(r.ca, r.cb);
        return true;
    };

    Track f, g;
    if (!project(f, u0, v0, speed)) return 15;
    const __m128 same = _mm_cmplt_ps(gap, splat(.08f));
    const __m128 speed1 = choose(same, speed, abs4(u1) + abs4(v1));
    __m128 sym = f.color;
    if (_mm_movemask_ps(same) == 15) {
        g = f;
    } else {
        if (!project(g, choose(same, u0, -u1), choose(same, v0, -v1), speed1)) return 15;
        const __m128 rel = exp_neg(abs4(f.error - g.error) * splat(.125f));
        const __m128 wf = choose(_mm_cmpgt_ps(f.error, g.error), rel, one) *
            (vis0 + splat(.12f)) * (f.conf + splat(.05f));
        const __m128 wg = choose(_mm_cmpgt_ps(g.error, f.error), rel, one) *
            (vis1 + splat(.12f)) * (g.conf + splat(.05f));
        sym = choose(same, f.color, (wf * f.color + wg * g.color) / (wf + wg));
    }
    const __m128 diff = abs4(vis0 - vis1), err = _mm_min_ps(f.error, g.error);
    const __m128 occ = _mm_max_ps(smooth(splat(.28f), splat(.78f), diff),
        smooth(splat(18), splat(40), err) * smooth(splat(.12f), splat(.45f), diff) * splat(.75f));
    const __m128 sv0 = (vis0 * vis0 + splat(.05f)) * f.ca + splat(1e-4f);
    const __m128 sv1 = (vis1 * vis1 + splat(.05f)) * g.cb + splat(1e-4f);
    const __m128 single = (sv0 * f.a + sv1 * g.b) / (sv0 + sv1);
    const __m128 value = sym + occ * (single - sym);
    const __m128 delta = abs4(rawA - rawB);
    const __m128 maxSpd = _mm_max_ps(speed, speed1);
    const __m128 weak = _mm_and_ps(_mm_cmplt_ps(_mm_max_ps(f.conf, g.conf), splat(.45f)),
        _mm_or_ps(_mm_cmplt_ps(delta, splat(42)),
                  _mm_and_ps(_mm_cmpgt_ps(maxSpd, splat(45)), _mm_cmplt_ps(delta, splat(88)))));
    const __m128 overlay = _mm_and_ps(_mm_cmple_ps(delta, splat(9)),
        _mm_and_ps(_mm_cmpgt_ps(maxSpd, splat(5)), _mm_cmpgt_ps(abs4(value - still), splat(8))));
    const __m128 fallback = _mm_and_ps(_mm_cmple_ps(delta, splat(3.5f)),
        _mm_and_ps(_mm_cmpgt_ps(err, splat(36)), _mm_cmplt_ps(occ, splat(.80f))));
    write4(dst, choose(stationary, still, value));
    return _mm_movemask_ps(_mm_andnot_ps(stationary, _mm_or_ps(weak, _mm_or_ps(overlay, fallback))));
}

// Four adjacent chroma (U/V) pixels per register, matching the scalar loop
// bit-for-bit on any grid ratio.
template<class StaticStructure>
static int gather_uv(const Pair& p, const Img& au, const Img& av, const Img& bu, const Img& bv,
                     const MidpointField& mf, FlowGrid f01, FlowGrid f10,
                     size_t mr0, size_t mr1, float ay, int x, int y, float t,
                     float csx, float csy, float ckx, float cky,
                     const uint8_t* rawAU, const uint8_t* rawAV,
                     const uint8_t* rawBU, const uint8_t* rawBV,
                     uint8_t* dstU, uint8_t* dstV,
                     const StaticStructure& isStatic) {
    const __m128 one = splat(1), t0 = splat(t), t1 = splat(1.f - t);
    __m128 u0, v0, u1, v1, vis0, vis1;
    interp_midpoint(mf, mr0, mr1, ay, x, csx, ckx, cky, u0, v0, u1, v1, vis0, vis1);

    const __m128 rAU = read4(rawAU), rBU = read4(rawBU);
    const __m128 rAV = read4(rawAV), rBV = read4(rawBV);
    const __m128 stillU = t1 * rAU + t0 * rBU;
    const __m128 stillV = t1 * rAV + t0 * rBV;
    const __m128 speed = abs4(u0) + abs4(v0);
    const __m128 gap = abs4(u0 + u1) + abs4(v0 + v1);
    const __m128 stationary = _mm_and_ps(_mm_cmplt_ps(speed, splat(.01f)), _mm_cmplt_ps(gap, splat(.02f)));
    if (_mm_movemask_ps(stationary) == 15) {
        write4(dstU, stillU);
        write4(dstV, stillV);
        return 0;
    }

    const int cw = au.w, ch = au.h;
    const float maxX = (float)cw - 4.f, maxY = (float)ch - 4.f;
    const float fmaxX = (float)f01.w - 1.f, fmaxY = (float)f01.h - 1.f;
    const __m128 fsx = splat(csx), fsy = splat(csy);
    const __m128 fkx = splat(ckx), fky = splat(cky);
    const __m128 negKx = _mm_xor_ps(splat(-0.f), fkx), negKy = _mm_xor_ps(splat(-0.f), fky);
    const __m128 X = splat((float)x) + _mm_setr_ps(0, 1, 2, 3), Y = splat((float)y);

    struct TrackUV { __m128 ua, va, ub, vb, ec, ca, cb, cu, cv, conf; };
    const auto project = [&](TrackUV& r, __m128 u, __m128 v, __m128 spd) {
        const __m128 xa = X - t0 * u, ya = Y - t0 * v, xb = X + t1 * u, yb = Y + t1 * v;
        if (!all_in_range(xa, ya, maxX, maxY) || !all_in_range(xb, yb, maxX, maxY)) return false;
        const Footprint pa(xa, ya, cw), pb(xb, yb, cw);
        r.ua = pa.sample(au); r.va = pa.sample(av);
        r.ub = pb.sample(bu); r.vb = pb.sample(bv);
        r.ec = abs4(r.ua - r.ub) + abs4(r.va - r.vb);
        r.ca = r.cb = one;

        const __m128 checkFlow = _mm_cmpgt_ps(spd, splat(3));
        if (_mm_movemask_ps(checkFlow)) {
            const __m128 fxa = xa * fsx, fya = ya * fsy, fxb = xb * fsx, fyb = yb * fsy;
            if (!all_in_range(fxa, fya, fmaxX, fmaxY) || !all_in_range(fxb, fyb, fmaxX, fmaxY))
                return false;
            const __m128 tol = splat(2.1f) + splat(.20f) * spd;
            const auto confidence = [&](FlowGrid grid, __m128 fx, __m128 fy, __m128 scX, __m128 scY) {
                __m128 dx, dy;
                Footprint(fx, fy, grid.w).flow(grid, dx, dy);
                const __m128 err = abs4(dx * scX - u) + abs4(dy * scY - v);
                return choose(checkFlow, smooth(tol * splat(1.65f), tol, err), one);
            };
            r.ca = confidence(f01, fxa, fya, fkx, fky);
            r.cb = confidence(f10, fxb, fyb, negKx, negKy);
        }

        const __m128 checkOcc = _mm_cmpgt_ps(spd, splat(3.5f));
        if (_mm_movemask_ps(checkOcc)) {
            const auto guard = [&](__m128 qx, __m128 qy, __m128& c) {
                const __m128 lx = (qx + splat(.5f)) * splat(2) - splat(.5f);
                const __m128 ly = (qy + splat(.5f)) * splat(2) - splat(.5f);
                const Footprint lfp(lx, ly, p.W);
                const __m128 d = abs4(lfp.sample(p.a) - lfp.sample(p.b));
                const int mask = _mm_movemask_ps(_mm_and_ps(checkOcc, _mm_cmplt_ps(d, splat(9))));
                for (int i = 0; i < 4; ++i)
                    if ((mask & (1 << i)) && isStatic((int)(lx[i] + .5f), (int)(ly[i] + .5f)))
                        c[i] *= smoothstep_v5(3.f, 9.f, d[i]);
            };
            guard(xa, ya, r.ca);
            guard(xb, yb, r.cb);
        }

        const __m128 wa = t1 * (r.ca + splat(.002f)), wb = t0 * (r.cb + splat(.002f));
        const __m128 sumW = wa + wb;
        r.cu = (wa * r.ua + wb * r.ub) / sumW;
        r.cv = (wa * r.va + wb * r.vb) / sumW;
        r.conf = _mm_max_ps(r.ca, r.cb);
        return true;
    };

    TrackUV f, g;
    if (!project(f, u0, v0, speed)) return 15;
    const __m128 same = _mm_cmplt_ps(gap, splat(.08f));
    const __m128 speed1 = choose(same, speed, abs4(u1) + abs4(v1));
    __m128 symU = f.cu, symV = f.cv;
    if (_mm_movemask_ps(same) == 15) {
        g = f;
    } else {
        if (!project(g, choose(same, u0, -u1), choose(same, v0, -v1), speed1)) return 15;
        const __m128 rel = exp_neg(abs4(f.ec - g.ec) * splat(.125f));
        const __m128 wt0 = choose(_mm_cmpgt_ps(f.ec, g.ec), rel, one) *
            (vis0 + splat(.12f)) * (f.conf + splat(.05f));
        const __m128 wt1 = choose(_mm_cmpgt_ps(g.ec, f.ec), rel, one) *
            (vis1 + splat(.12f)) * (g.conf + splat(.05f));
        const __m128 invWt = one / (wt0 + wt1);
        symU = choose(same, f.cu, (wt0 * f.cu + wt1 * g.cu) * invWt);
        symV = choose(same, f.cv, (wt0 * f.cv + wt1 * g.cv) * invWt);
    }

    const __m128 occDiff = abs4(vis0 - vis1);
    const __m128 occGate = smooth(splat(.28f), splat(.78f), occDiff);
    const __m128 sv0 = (vis0 * vis0 + splat(.05f)) * f.ca + splat(1e-4f);
    const __m128 sv1 = (vis1 * vis1 + splat(.05f)) * g.cb + splat(1e-4f);
    const __m128 invS = one / (sv0 + sv1);
    const __m128 singleU = (sv0 * f.ua + sv1 * g.ub) * invS;
    const __m128 singleV = (sv0 * f.va + sv1 * g.vb) * invS;
    const __m128 outU = symU + occGate * (singleU - symU);
    const __m128 outV = symV + occGate * (singleV - symV);

    const __m128 eStC = abs4(rAU - rBU) + abs4(rAV - rBV);
    const __m128 maxSpdC = _mm_max_ps(speed, speed1);
    const __m128 weak = _mm_and_ps(_mm_cmplt_ps(_mm_max_ps(f.conf, g.conf), splat(.45f)),
        _mm_or_ps(_mm_cmplt_ps(eStC, splat(30)),
                  _mm_and_ps(_mm_cmpgt_ps(maxSpdC, splat(22)), _mm_cmplt_ps(eStC, splat(64)))));
    const __m128 fallback = _mm_and_ps(_mm_cmple_ps(eStC, splat(4)),
        _mm_and_ps(_mm_cmpgt_ps(_mm_min_ps(f.ec, g.ec), splat(30)), _mm_cmplt_ps(occGate, splat(.80f))));

    write4(dstU, choose(stationary, stillU, outU));
    write4(dstV, choose(stationary, stillV, outV));
    return _mm_movemask_ps(_mm_andnot_ps(stationary, _mm_or_ps(weak, fallback)));
}

} // namespace lite4
#endif
