// SPDX-License-Identifier: MIT
// Struck-through text (kiln.ui's text_strike slot, text_strike.h) on a headless Dear ImGui context under ASan/UBSan: a bar
// over each line Dear ImGui lays out, for the slots' text calls, in the text's colour. Played: nothing outside a frame
// callback; no bar while off; draw_text (shadow and text each with a bar); draw_text_in with newlines and wrap widths from
// 40 to 400 (one bar per laid out line, over that line's glyphs); spaces at a line's end; text, text_colored, text_disabled
// and text_wrapped in a window; nesting, one end too many; a draw scope's end and the frame's end.
#include "../draw_slots.h"
#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

namespace kui {
bool drawing = false;
bool in_frame() { return drawing; }
void style_push(uint32_t) {}
void style_pop() {}
bool style_push_font(uint32_t) { return false; }
void image_draw(KilnHandle, float, float) {}
bool image_button(const char*, KilnHandle, float, float) { return false; }
}  // namespace kui

static int g_fail = 0, g_checks = 0;
#define CHECK(cond)                                                     \
    do {                                                                \
        ++g_checks;                                                     \
        if (!(cond)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++g_fail;                                                   \
        }                                                               \
    } while (0)

static KilnStr str(const char* s) { return KilnStr{s, std::strlen(s)}; }

// What one call added to a draw list: its bars (quads of the white pixel) and its glyph quads.
struct Quad {
    float x0, y0, x1, y1;
    ImU32 color;
};
struct Added {
    std::vector<Quad> bars, glyphs;
};
template <class Call>
static Added added(ImDrawList* d, Call call) {
    const int from = d->VtxBuffer.Size;
    call();
    Added a;
    const ImVec2 white = ImGui::GetDrawListSharedData()->TexUvWhitePixel;
    for (int i = from; i + 3 < d->VtxBuffer.Size; i += 4) {
        const ImDrawVert& v0 = d->VtxBuffer[i];
        const ImDrawVert& v2 = d->VtxBuffer[i + 2];
        const Quad q{v0.pos.x, v0.pos.y, v2.pos.x, v2.pos.y, v0.col};
        (v0.uv.x == white.x && v0.uv.y == white.y ? a.bars : a.glyphs).push_back(q);
    }
    return a;
}

// One bar per line of text laid out from (x, y) at `size`: in that line, from x to about the last glyph's end.
static void check_lines(const Added& a, float x, float y, float size, size_t lines) {
    CHECK(a.bars.size() == lines);
    for (const Quad& bar : a.bars) {
        CHECK(std::fabs(bar.x0 - x) < 1.0f && bar.x1 > bar.x0);
        const float line = std::floor((bar.y0 - y) / size);
        CHECK(line >= 0 && bar.y1 <= y + (line + 1) * size + 0.5f);
        float right = -1;
        for (const Quad& g : a.glyphs)
            if (g.color == bar.color && std::floor(((g.y0 + g.y1) * 0.5f - y) / size) == line) right = std::max(right, g.x1);
        CHECK(right >= 0 && std::fabs(bar.x1 - right) <= size * 0.5f);
        if (!(right >= 0 && std::fabs(bar.x1 - right) <= size * 0.5f))
            std::printf("  line %.0f at y %.0f: bar %.1f..%.1f, glyphs end at %.1f\n", line, bar.y0, bar.x0, bar.x1, right);
    }
}

static void begin_frame() {
    ImGui::NewFrame();
    kui::drawing = true;
}
static void end_frame() {
    kui_draw::v3_frame_end();
    kui::drawing = false;
    ImGui::Render();
}

int main() {
    // outside a frame callback: nothing is counted
    kui_draw::t_text_strike(true);
    CHECK(!kui::striking());

    IMGUI_CHECKVERSION();
    ImGui::CreateContext();
    ImGuiIO& io = ImGui::GetIO();
    io.IniFilename = nullptr;
    io.DisplaySize = ImVec2(1280, 8000);  // ImGui draws no line below the clip rect: the narrow wraps need them all
    io.DeltaTime = 1.0f / 60;
    io.Fonts->AddFontDefault();
    unsigned char* pixels = nullptr;
    int fw = 0, fh = 0;
    io.Fonts->GetTexDataAsRGBA32(&pixels, &fw, &fh);

    // ---- draw_text and draw_text_in, on the foreground list ----
    begin_frame();
    ImDrawList* fg = ImGui::GetForegroundDrawList();
    const float size = ImGui::GetFontSize() * 2;
    ImFont* font = ImGui::GetFont();
    const char* plain = "Sell 20 planks";
    auto a = added(fg, [&] { kui_draw::t_draw_text(100, 50, 0xffffffffu, size, str(plain)); });
    CHECK(a.bars.empty() && !a.glyphs.empty());

    kui_draw::t_text_strike(true);
    CHECK(kui::striking());
    a = added(fg, [&] { kui_draw::t_draw_text(100, 50, 0x80ff40ffu, size, str(plain)); });
    CHECK(a.bars.size() == 2);  // the shadow's and the text's
    if (a.bars.size() == 2) {
        const float width = font->CalcTextSizeA(size, FLT_MAX, 0.0f, plain).x;
        const kui::StrikeBar bar = kui::strike_bar(font, size);
        CHECK(bar.thick >= 1 && bar.top > size * 0.25f && bar.top + bar.thick < size * 0.85f);
        CHECK(a.bars[0].x0 == 101 && a.bars[0].y0 == 51 + bar.top && a.bars[0].color != a.bars[1].color);
        CHECK(a.bars[1].x0 == 100 && a.bars[1].y0 == 50 + bar.top && a.bars[1].y1 == 50 + bar.top + bar.thick);
        CHECK(std::fabs(a.bars[1].x1 - (100 + width)) < 0.01f);
        CHECK(a.bars[1].color == kui_draw::col(0x80ff40ffu));
    }

    // trailing spaces are not struck, a line of spaces or an empty line has no bar
    a = added(fg, [&] { kui_draw::t_draw_text_in(KILN_UI_LAYER_FOREGROUND, 20, 100, 0xffffffffu, size, 0, str("ab   \n\n   \ncd")); });
    CHECK(a.bars.size() == 2);
    if (a.bars.size() == 2) {
        CHECK(std::fabs(a.bars[0].x1 - (20 + font->CalcTextSizeA(size, FLT_MAX, 0.0f, "ab").x)) < 0.01f);
        CHECK(a.bars[1].y0 == a.bars[0].y0 + 3 * size);
    }

    // wrapped: the lines ImGui lays out, at every width
    const char* long_text = "Bring the smith twelve iron bars and a bundle of dry wood before the moon is up. "
                            "Supercalifragilisticexpialidocious-ironworking, then rest.\nA second paragraph follows here.";
    for (float wrap = 40; wrap <= 400; wrap += 7) {
        const float height = font->CalcTextSizeA(size, FLT_MAX, wrap, long_text).y;
        const size_t lines = static_cast<size_t>(std::lround(height / size));
        a = added(fg, [&] { kui_draw::t_draw_text_in(KILN_UI_LAYER_FOREGROUND, 10, 0, 0xffffffffu, size, wrap, str(long_text)); });
        check_lines(a, 10, 0, size, lines);
    }

    // nesting, one end too many
    kui_draw::t_text_strike(true);
    kui_draw::t_text_strike(false);
    CHECK(kui::striking());
    kui_draw::t_text_strike(false);
    CHECK(!kui::striking());
    kui_draw::t_text_strike(false);
    kui_draw::t_text_strike(true);
    CHECK(kui::striking() && kui::strike_depth() == 1);
    kui_draw::t_text_strike(false);
    a = added(fg, [&] { kui_draw::t_draw_text(100, 50, 0xffffffffu, size, str(plain)); });
    CHECK(a.bars.empty());

    // a draw scope's end ends what the drawing inside left open, and keeps what was open before it
    kui_draw::t_text_strike(true);
    const kui_draw::PushDepths before = kui_draw::push_depths();
    kui_draw::t_text_strike(true);
    kui_draw::t_text_strike(true);
    kui_draw::unwind_pushes_to(before);
    CHECK(kui::strike_depth() == 1);
    end_frame();
    CHECK(!kui::striking());

    // ---- the window text calls: the cursor's place, the window's wrap, the text's colour ----
    ImVec2 at{}, box{};
    float line = 0;
    for (int n = 0; n < 3; ++n) {
        begin_frame();
        ImGui::SetNextWindowPos(ImVec2(0, 0));
        ImGui::SetNextWindowSize(ImVec2(260, 600));
        ImGui::Begin("strike");
        ImDrawList* d = ImGui::GetWindowDrawList();
        line = ImGui::GetFontSize();
        kui_draw::t_text_strike(true);
        const auto one = [&](const char* text, ImU32 color, auto call) {
            at = ImGui::GetCursorScreenPos();
            a = added(d, call);
            box = ImGui::GetItemRectSize();
            if (n < 1) return;  // the first frame's window has no size yet
            check_lines(a, at.x, at.y, line, static_cast<size_t>(std::lround(box.y / line)));
            for (const Quad& bar : a.bars) CHECK(bar.color == color);
            CHECK(!a.bars.empty() && text != nullptr);
        };
        one(plain, ImGui::GetColorU32(ImGuiCol_Text), [&] { kui_draw::t_text(str(plain)); });
        one(plain, kui_draw::col(0xff0000ffu), [&] { kui_draw::t_text_colored(0xff0000ffu, str(plain)); });
        one(plain, ImGui::GetColorU32(ImGuiCol_TextDisabled), [&] { kui_draw::t_text_disabled(str(plain)); });
        one(long_text, ImGui::GetColorU32(ImGuiCol_Text), [&] { kui_draw::t_text_wrapped(str(long_text)); });
        CHECK(n < 1 || box.y > 3 * line);  // it did wrap
        kui_draw::t_text_strike(false);
        a = added(d, [&] { kui_draw::t_text_wrapped(str(long_text)); });
        CHECK(a.bars.empty());
        ImGui::End();
        end_frame();
    }

    ImGui::DestroyContext();
    std::printf("text_strike_test: %d checks, %d failed\n", g_checks, g_fail);
    return g_fail ? 1 : 0;
}
