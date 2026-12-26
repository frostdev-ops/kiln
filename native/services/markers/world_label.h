// SPDX-License-Identifier: MIT
// The world surface's draw decision, shared with the Linux host test. Compass drawing stays separate.
#ifndef KILN_MARKERS_WORLD_LABEL_H
#define KILN_MARKERS_WORLD_LABEL_H
#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <string>
#include <string_view>
#include "compass.h"
#include "services/kiln_render.h"
#include "services/kiln_markers.h"

namespace kmk {
inline bool has_text_styles(const KilnRenderApi* render) {
    return render && render->header.size >= offsetof(KilnRenderApi, text_styled) + sizeof(render->text_styled) && render->text_styled;
}

inline bool world_label_has_draw(uint32_t rgba, std::string_view text, uint32_t text_style, bool has_styled) {
    return (rgba & 0xffu) != 0 || (has_styled && text_style != 0 && !text.empty());
}

inline void draw_world_label(const KilnRenderApi& render, float x, float y, float scale, uint32_t rgba,
                             const std::string& text, uint32_t text_style, bool show_icon, uint32_t appearance = 0, float bar = 0,
                             KilnHandle image = 0, uint32_t shape = 0, double distance = 0, float marker_scale = 1.0f) {
    const float base = scale > 0 && std::isfinite(scale) ? std::clamp(scale, kMinEffectiveScale, kMaxEffectiveScale) : 1.0f;
    const float ms = normalize_scale_f(marker_scale);
    const float es = base * ms;
    const float s = es > 0 && std::isfinite(es) ? std::clamp(es, kMinEffectiveScale, kMaxEffectiveScale) : base;
    const uint8_t alpha = static_cast<uint8_t>(rgba & 0xffu);
    if (alpha != 0) {
        if (image && render.header.size >= offsetof(KilnRenderApi, image) + sizeof(render.image) && render.image) {
            const float r = 12 * s;
            render.image(image, x - r, y - r, x + r, y + r, 0, 0, 1, 1, rgba);
        } else if (show_icon) {
            const float r = 5 * s;
            const uint32_t outline = scale_alpha(kMarkerOutlineRgba, alpha);
            const uint32_t glyph = appearance & KILN_MARKER_APPEAR_SHAPE ? shape : 0;
            if (glyph == 1 && render.circle) {
                render.circle(x, y, r, rgba, 0, s, 1);
                render.circle(x, y, r, outline, 0, s, 0);
            } else if (glyph == 2 && render.rect) {
                render.rect(x - r, y - r, x + r, y + r, rgba, 0, s, 1);
                render.rect(x - r, y - r, x + r, y + r, outline, 0, s, 0);
            } else if (glyph != 3 && render.polyline) {
                const float xy[8] = {x, y - r, x + r, y, x, y + r, x - r, y};
                render.polyline(xy, 4, rgba, 1.0f, 1, 1);
                render.polyline(xy, 4, outline, 1.0f, 1, 0);
            }
        }
    }
    if (!text.empty()) {
        if (text_style && has_text_styles(&render))
            render.text_styled(text_style, x, y - 24 * s, text.c_str(), 0, KILN_RENDER_TEXT_CENTER_X);
        else if (alpha != 0 && render.text)
            render.text(x, y - 24 * s, rgba, 14 * s, KILN_RENDER_TEXT_CENTER_X | KILN_RENDER_TEXT_OUTLINE,
                        KilnStr{text.data(), text.size()});
    }
    if (alpha == 0) return;
    float below = y + 10 * s;
    if ((appearance & KILN_MARKER_APPEAR_DISTANCE) && std::isfinite(distance)) {
        char value[48];
        const int n = std::snprintf(value, sizeof value, "%.0fm", distance);
        if (n > 0 && render.text) render.text(x, below, rgba, 12 * s, KILN_RENDER_TEXT_CENTER_X | KILN_RENDER_TEXT_OUTLINE,
                                              KilnStr{value, std::min<size_t>(n, sizeof value - 1)});
        below += 14 * s;
    }
    if ((appearance & KILN_MARKER_APPEAR_BAR) && render.rect) {
        const float width = 56 * s, height = 6 * s;
        const float x0 = x - width / 2, y0 = below + 3 * s;
        render.rect(x0, y0, x0 + width, y0 + height, scale_alpha(kMarkerBarBgRgba, alpha), 0, 0, 1);
        if (bar > 0) render.rect(x0, y0, x0 + width * std::clamp(bar, 0.0f, 1.0f), y0 + height, rgba, 0, 0, 1);
        render.rect(x0, y0, x0 + width, y0 + height, scale_alpha(kMarkerOutlineRgba, alpha), 0, s, 0);
    }
}
} // namespace kmk
#endif
