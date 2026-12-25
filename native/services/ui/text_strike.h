// SPDX-License-Identifier: MIT
// Struck-through text (since 1.0; kiln_ui.h text_strike): a count per drawing thread that the text calls ask, and the bars
// drawn over the lines Dear ImGui's AddText lays out.
#pragma once
#include <algorithm>
#include <cfloat>
#include <cmath>
#include <cstring>

#include "imgui.h"
#include "imgui_internal.h"  // ImFontCalcWordWrapPositionEx, ImTextCalcWordWrapNextLineStart: AddText's own line breaks

namespace kui {

// text_strike(true) calls still open on this thread (draw_slots_v3.inl counts them off at a draw scope's end).
inline int& strike_depth() {
    thread_local int depth = 0;
    return depth;
}
inline bool striking() { return strike_depth() > 0; }

// The bar for `font` at `size`: its top below the line's top, and its thickness. Through the middle of the face's small x.
struct StrikeBar {
    float top, thick;
};
inline StrikeBar strike_bar(ImFont* font, float size) {
    StrikeBar bar{size * 0.55f, std::max(1.0f, std::floor(size / 14.0f + 0.5f))};
    if (font && size > 0) {
        ImFontBaked* baked = font->GetFontBaked(std::clamp(size, 1.0f, 512.0f));
        const ImFontGlyph* x = baked ? baked->FindGlyph(static_cast<ImWchar>('x')) : nullptr;
        if (x && x->Visible && baked->Size > 0) bar.top = (x->Y0 + x->Y1) * 0.5f * (size / baked->Size);
    }
    bar.top = std::floor(bar.top - bar.thick * 0.5f + 0.5f);
    return bar;
}

// One bar per line of [text, end) as AddText(font, size, pos, ..., wrap) lays it out: lines break at '\n' and, with
// wrap > 0, where ImGui breaks them. Blanks at a line's end are not struck.
inline void strike_lines(ImDrawList* d, ImFont* font, float size, ImVec2 pos, ImU32 color, const char* text, const char* end,
                         float wrap) {
    if (!d || !font || !text || !end || !(size > 0) || !(color & IM_COL32_A_MASK)) return;
    if (!std::isfinite(pos.x) || !std::isfinite(pos.y)) return;
    const StrikeBar bar = strike_bar(font, size);
    const float x = std::trunc(pos.x);  // as ImFont::RenderText snaps the text
    float y = std::trunc(pos.y);
    const char* s = text;
    while (s < end) {
        const char* newline = static_cast<const char*>(std::memchr(s, '\n', static_cast<size_t>(end - s)));
        const char* stop = newline ? newline : end;
        const char* cut = stop;
        if (wrap > 0 && s < stop) {
            cut = ImFontCalcWordWrapPositionEx(font, size, s, stop, wrap);
            if (cut <= s || cut > stop) cut = stop;
        }
        const char* tail = cut;
        while (tail > s && (tail[-1] == ' ' || tail[-1] == '\t' || tail[-1] == '\r')) --tail;
        if (tail > s) {
            const float width = font->CalcTextSizeA(size, FLT_MAX, 0.0f, s, tail).x;
            d->AddRectFilled(ImVec2(x, y + bar.top), ImVec2(x + width, y + bar.top + bar.thick), color);
        }
        if (cut < stop) s = ImTextCalcWordWrapNextLineStart(cut, end, 0);
        else s = newline ? newline + 1 : end;
        y += size;
    }
}

}  // namespace kui
