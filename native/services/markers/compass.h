// SPDX-License-Identifier: MIT
// kiln.markers' drawn compass strip and the follow smoothing (chapter 04 §4.5 "Compass", §4.4 POSE interpolation). Pure
// math and draw helpers, header-only, shared by the frame callback and the host tests.
//
// The strip covers the full 360 degrees, centred horizontally at y = 54 * scale, width = min(640 * scale, 0.9 * frame
// width). A point's bearing is atan2(dx, dz) (north = +Z = 0, east = +X = pi/2); its place on the strip is
// width/2 + (wrap(bearing - heading) / 2 pi) * stripWidth with wrap into [-pi, pi). No native 40 m cut-off applies.
#ifndef KILN_MARKERS_COMPASS_H
#define KILN_MARKERS_COMPASS_H
#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <string_view>

#include "services/kiln_render.h"

namespace kmk {

constexpr double kTwoPi = 6.28318530717958647692;
constexpr double kPiD = 3.14159265358979323846;

inline constexpr uint32_t kMarkerOutlineRgba = 0x000000c0u;
inline constexpr uint32_t kMarkerBarBgRgba = 0x00000096u;
inline constexpr uint32_t kCompassStripRgba = 0xffffff60u;

// Scales base_rgba's alpha proportionally by alpha (0..255) using rounded integer math.
// alpha == 255 returns base_rgba unchanged; alpha == 0 sets alpha to 0.
inline constexpr uint32_t scale_alpha(uint32_t base_rgba, uint8_t alpha) {
    return (base_rgba & 0xffffff00u) | (((base_rgba & 0xffu) * static_cast<uint32_t>(alpha) + 127u) / 255u);
}

inline constexpr double kMinMarkerScaleD = 0.1;
inline constexpr double kMaxMarkerScaleD = 8.0;
inline constexpr float kMinMarkerScale = 0.1f;
inline constexpr float kMaxMarkerScale = 8.0f;
inline constexpr float kMinEffectiveScale = 0.1f;
inline constexpr float kMaxEffectiveScale = 16.0f;

// MarkerSpec.MapScale (kiln#330): any positive finite multiple of the game's icon size, as given; else the game's size.
inline float map_scale_of(float v) { return std::isfinite(v) && v > 0.0f ? v : 1.0f; }

// Normalizes a user-supplied scale to a sane positive finite value in [kMinMarkerScale, kMaxMarkerScale].
// 0, negative, NaN or -Inf fall back to 1.0; tiny positive values clamp to kMinMarkerScale; huge or +Inf clamp to
// kMaxMarkerScale. Sets *adjusted when the input was altered.
inline float normalize_scale_f(float v, bool* adjusted = nullptr) {
    if (std::isnan(v) || v <= 0.0f) {
        if (adjusted) *adjusted = true;
        return 1.0f;
    }
    if (v > kMaxMarkerScale) {
        if (adjusted) *adjusted = true;
        return kMaxMarkerScale;
    }
    if (v < kMinMarkerScale) {
        if (adjusted) *adjusted = true;
        return kMinMarkerScale;
    }
    if (adjusted) *adjusted = false;
    return v + 0.0f;
}

inline double normalize_scale_d(double v, bool* adjusted = nullptr) {
    if (std::isnan(v) || v <= 0.0) {
        if (adjusted) *adjusted = true;
        return 1.0;
    }
    if (v > kMaxMarkerScaleD) {
        if (adjusted) *adjusted = true;
        return kMaxMarkerScaleD;
    }
    if (v < kMinMarkerScaleD) {
        if (adjusted) *adjusted = true;
        return kMinMarkerScaleD;
    }
    if (adjusted) *adjusted = false;
    return v + 0.0;
}

struct Strip {
    float cx = 0, y = 0, width = 0, scale = 1;
};

inline Strip strip_of(float frame_width, float base_scale, float scale_mul) {
    Strip s;
    const float base = base_scale > 0 && std::isfinite(base_scale)
                           ? std::clamp(base_scale, kMinEffectiveScale, kMaxEffectiveScale)
                           : 1.0f;
    const float mul = normalize_scale_f(scale_mul);
    const float eff = base * mul;
    s.scale = eff > 0 && std::isfinite(eff) ? std::clamp(eff, kMinEffectiveScale, kMaxEffectiveScale) : base;
    s.cx = frame_width / 2;
    // Keep the strip anchored under the game's compass bar (54 * base) across mod scale changes,
    // nudging down only if a very large scale would clip the diamond off the top edge.
    s.y = std::max(54 * base, 8 * s.scale + 4 * base);
    s.width = std::min(640 * s.scale, 0.9f * frame_width);
    return s;
}

inline Strip strip_of(float frame_width, float scale) { return strip_of(frame_width, scale, 1.0f); }

// a in [-pi, pi)
inline double wrap_pi(double a) {
    if (!std::isfinite(a)) return 0;
    a = std::fmod(a + kPiD, kTwoPi);
    if (a < 0) a += kTwoPi;
    return a - kPiD;
}

inline double bearing_to(const double cam[3], double x, double z) { return std::atan2(x - cam[0], z - cam[2]); }

inline float strip_x(const Strip& s, double heading, double bearing) {
    return s.cx + static_cast<float>(wrap_pi(bearing - heading) / kTwoPi) * s.width;
}

// Linear from the last applied position to the newest over 100 ms, clamped (no extrapolation).
inline void interpolate(const double from[3], const double to[3], double elapsed_ms, double out[3]) {
    double t = elapsed_ms / 100.0;
    if (!(t > 0)) t = 0;
    if (t > 1) t = 1;
    for (int i = 0; i < 3; ++i) out[i] = from[i] + (to[i] - from[i]) * t;
}

struct CompassItem {
    float x = 0;
    uint32_t rgba = 0xffffffffu;
    std::string_view text;
    double distance = 0;
    float marker_scale = 1.0f;
};

inline void draw_compass_diamond(const KilnRenderApi& render, float x, float y, float r, uint32_t rgba) {
    const uint8_t alpha = static_cast<uint8_t>(rgba & 0xffu);
    if (alpha == 0 || !render.polyline) return;
    const float xy[8] = {x, y - r, x + r, y, x, y + r, x - r, y};
    render.polyline(xy, 4, rgba, 1.0f, 1, 1);
    render.polyline(xy, 4, scale_alpha(kMarkerOutlineRgba, alpha), 1.0f, 1, 0);
}

inline void draw_compass_strip_line(const KilnRenderApi& render, const Strip& st, uint8_t max_alpha) {
    if (max_alpha == 0 || !render.line) return;
    const uint32_t color = scale_alpha(kCompassStripRgba, max_alpha);
    if ((color & 0xffu) == 0) return;
    render.line(st.cx - st.width / 2, st.y, st.cx + st.width / 2, st.y, color, 1.0f * st.scale);
}

inline void draw_compass_entry(const KilnRenderApi& render, const Strip& st, float x, uint32_t rgba,
                               std::string_view text, double distance, float marker_scale = 1.0f) {
    const uint8_t alpha = static_cast<uint8_t>(rgba & 0xffu);
    if (alpha == 0) return;
    const float ms = normalize_scale_f(marker_scale);
    const float es = st.scale * ms;
    const float s = es > 0 && std::isfinite(es) ? std::clamp(es, kMinEffectiveScale, kMaxEffectiveScale) : st.scale;
    draw_compass_diamond(render, x, st.y, 8 * s, rgba);
    if (!render.text) return;
    char line[192];
    const char* ptr = text.empty() ? "" : text.data();
    const int len = static_cast<int>(text.size() > 128 ? 128 : text.size());
    const int n = std::snprintf(line, sizeof line, "%.*s %.0fm", len, ptr, distance);
    if (n > 0)
        render.text(x, st.y + 12 * s, rgba, 12 * s,
                    KILN_RENDER_TEXT_CENTER_X | KILN_RENDER_TEXT_OUTLINE,
                    KilnStr{line, static_cast<size_t>(n < static_cast<int>(sizeof line) ? n : sizeof line - 1)});
}

inline void draw_compass_strip(const KilnRenderApi& render, const Strip& st, const CompassItem* items, size_t count) {
    uint8_t max_alpha = 0;
    for (size_t i = 0; i < count; ++i)
        max_alpha = std::max(max_alpha, static_cast<uint8_t>(items[i].rgba & 0xffu));
    if (max_alpha == 0) return;
    draw_compass_strip_line(render, st, max_alpha);
    for (size_t i = 0; i < count; ++i)
        draw_compass_entry(render, st, items[i].x, items[i].rgba, items[i].text, items[i].distance, items[i].marker_scale);
}

}  // namespace kmk
#endif
