// SPDX-License-Identifier: MIT
// kiln.ui.theme (native/core/abi/services/kiln_ui_theme.h): the foundation of Kiln's game-look UI. The design's tokens
// (theme_tokens.h) with the player's settings and mods' scoped overrides; Dear ImGui's style made from them for plain
// ImGui windows; the one UI scale (ui_scale.h/.cpp); the design's type scale as kiln.render text styles; the game's UI art
// (game_art.cpp) drawn in nine pieces or as tinted masks (nine_slice.h); the game's UI sounds through kiln.audio.
#include <windows.h>
#ifdef _MSC_VER
#include <intrin.h>
#define KILN_THEME_RETURN_ADDRESS() _ReturnAddress()
#else
#define KILN_THEME_RETURN_ADDRESS() __builtin_return_address(0)
#endif

#include <atomic>
#include <cmath>
#include <cstring>
#include <mutex>
#include <vector>

#include "imgui.h"
#include "imgui_internal.h"
#include "font_metrics.h"
#include "game_art.h"
#include "nine_slice.h"
#include "services/kiln_audio.h"
#include "text_strike.h"
#include "text_style.h"
#include "theme.h"
#include "theme_tokens.h"
#include "ui.h"
#include "window_skin.h"

namespace kui {
namespace {

// ---- the player's settings (any thread) ----
std::atomic<float> g_text_scale{1.0f};
std::atomic<bool> g_sounds{true}, g_reduced{false};
std::atomic<uint32_t> g_revision{1};
std::atomic<uint32_t> g_pad_family{KILN_UI_PAD_XBOX};  // KILN_UI_PAD_CURRENT's family (theme_set_pad_family)

KilnUiTokens base_tokens() {
    theme::Player p;
    p.text_scale = g_text_scale.load(std::memory_order_relaxed);
    p.sounds = g_sounds.load(std::memory_order_relaxed);
    p.reduced_motion = g_reduced.load(std::memory_order_relaxed);
    return theme::defaults(p, g_revision.load(std::memory_order_relaxed));
}

// ---- pushes of this frame (render thread, inside a frame) ----
struct Pushed {
    bool look;              // push_look (else push_tokens)
    size_t style_depth;     // style.cpp's depth before a look push
    KilnUiTokens tokens;    // the tokens in effect after this push
};
std::vector<Pushed> g_stack;
int g_stack_frame = -1;
constexpr size_t kMaxDepth = 32;

// A frame's leftovers go when the next frame first uses the stack (style.cpp's style_frame_end already popped the looks).
void sync_frame() {
    const int f = ImGui::GetCurrentContext() ? ImGui::GetFrameCount() : -1;
    if (f != g_stack_frame) {
        g_stack.clear();
        g_stack_frame = f;
    }
}

KilnUiTokens current() {
    if (in_frame()) {
        sync_frame();
        if (!g_stack.empty()) return g_stack.back().tokens;
    }
    return base_tokens();
}

ImVec4 c4(uint32_t rgba, float alpha_mul = 1.0f) {
    return ImVec4(look::ch(rgba, 24) / 255.f, look::ch(rgba, 16) / 255.f, look::ch(rgba, 8) / 255.f, look::ch(rgba, 0) / 255.f * alpha_mul);
}
ImU32 u32(uint32_t rgba) {
    return IM_COL32(look::ch(rgba, 24), look::ch(rgba, 16), look::ch(rgba, 8), look::ch(rgba, 0));
}

// A native plugin's call (it exports kiln_plugin_main): set_player is Kiln.Ui's (ui.cpp's caller_is_plugin, the same rule).
bool from_plugin(void* ret) {
#ifdef _WIN32
    HMODULE m = nullptr;
    return GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                              static_cast<LPCWSTR>(ret), &m) &&
           m && GetProcAddress(m, "kiln_plugin_main") != nullptr;
#else
    (void)ret;
    return false;
#endif
}

ImDrawList* layer_list(uint32_t layer) {
    switch (layer) {
        case KILN_UI_LAYER_BACKGROUND: return ImGui::GetBackgroundDrawList();
        case KILN_UI_LAYER_FOREGROUND: return ImGui::GetForegroundDrawList();
        default: return ImGui::GetWindowDrawList();
    }
}

// Kiln's type styles for kiln.render's styled text (text_style.h's resolver): the tokens in effect.
bool resolve_ui_style(uint32_t id, textstyle::UiResolved* out) {
    if (!theme::is_ui_style(id) || !out) return false;
    const KilnUiTokens t = current();
    const KilnUiTypeToken& tt = t.type[theme::type_index(id)];
    textstyle::Style s;
    s.available = true;
    s.size_units = tt.size * t.text_scale;
    s.spacing = tt.tracking;
    s.bold = (tt.face & 1) != 0;
    s.italic = (tt.face & 2) != 0;
    s.uppercase = tt.uppercase != 0;
    s.fill = t.colors[tt.color < KILN_UI_TOKEN_COLOR_COUNT ? static_cast<int>(tt.color) : static_cast<int>(KILN_UI_TOKEN_INK)];
    out->style = s;
    out->unit_pixels = theme_unit_pixels();
    return true;
}
[[maybe_unused]] const bool g_resolver_set = (textstyle::ui_resolver() = &resolve_ui_style, true);

// ---- sounds ----
std::mutex g_sound_mu;
art::Limiter g_limiter;
std::atomic<uint32_t> g_played{0}, g_skipped{0};
std::atomic<bool> g_no_audio_said{false};

const KilnAudioApi* audio() {
    const auto* a = g_api ? static_cast<const KilnAudioApi*>(g_api->service(KilnStr{KILN_AUDIO_SERVICE, sizeof(KILN_AUDIO_SERVICE) - 1}, 1)) : nullptr;
    return a && a->header.size >= offsetof(KilnAudioApi, play) + sizeof(void*) && a->play ? a : nullptr;
}

// ---- the table's slots ----
KilnResult KILN_CALL t_tokens(KilnUiTokens* out) {
    if (!out || out->size < sizeof(KilnUiTokens)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    *out = current();
    out->size = size;
    return KILN_OK;
}

KilnResult KILN_CALL t_push_tokens(const KilnUiTokenOverride* o) {
    if (!o || o->size < sizeof(KilnUiTokenOverride)) return KILN_ERR_INVALID_ARGUMENT;
    if (!in_frame()) return KILN_ERR_WRONG_THREAD;
    sync_frame();
    if (g_stack.size() >= kMaxDepth) return KILN_ERR_UNAVAILABLE;
    const KilnUiTokens before = g_stack.empty() ? base_tokens() : g_stack.back().tokens;
    g_stack.push_back({false, 0, theme::apply(before, *o)});
    return KILN_OK;
}

bool KILN_CALL t_push_look(uint32_t) {
    if (!in_frame() || !ImGui::GetCurrentContext()) return false;
    sync_frame();
    if (g_stack.size() >= kMaxDepth) return false;
    const KilnUiTokens t = current();
    // the game's regular face, else the overlay's default: its em sets the body text's ImGui size
    ImFont* font = style_font(KILN_UI_FONT_GAME);
    ImFont* sized = font ? font : ImGui::GetIO().FontDefault ? ImGui::GetIO().FontDefault : ImGui::GetIO().Fonts->Fonts.Size ? ImGui::GetIO().Fonts->Fonts[0] : nullptr;
    const float em = font_em(sized);
    ImGuiStyle st;
    theme_make_style(t, theme_unit_pixels(), em, st);
    uint32_t roles[16];
    theme::roles(t, roles);
    const size_t depth = style_depth();
    style_push_custom(st, font, t.type[theme::type_index(KILN_TEXT_STYLE_UI_BODY)].size * em, roles);
    g_stack.push_back({true, depth, t});
    return true;
}

void KILN_CALL t_pop() {
    if (!in_frame()) return;
    sync_frame();
    if (g_stack.empty()) return;
    const Pushed p = g_stack.back();
    g_stack.pop_back();
    // only the look this push made: a caller that popped it through kiln.ui's pop_style already does not pop another's
    if (p.look && style_depth() == p.style_depth + 1) style_pop();
}

KilnResult KILN_CALL t_set_player(const KilnUiThemePlayer* p) {
    if (from_plugin(KILN_THEME_RETURN_ADDRESS())) {
        static std::atomic<bool> said{false};
        if (!said.exchange(true)) logf(KILN_LOG_WARN, "ui: a native plugin called kiln.ui.theme set_player: refused (the player chooses)");
        return KILN_ERR_UNAVAILABLE;
    }
    if (!p || p->size < sizeof(KilnUiThemePlayer)) return KILN_ERR_INVALID_ARGUMENT;
    g_text_scale.store(theme::snap_text_scale(p->text_scale), std::memory_order_relaxed);
    g_sounds.store(p->sounds != 0, std::memory_order_relaxed);
    g_reduced.store(p->reduced_motion != 0, std::memory_order_relaxed);
    g_revision.fetch_add(1, std::memory_order_relaxed);
    return KILN_OK;
}

KilnResult KILN_CALL t_scale(KilnUiScale* out) {
    if (!out || out->size < sizeof(KilnUiScale)) return KILN_ERR_INVALID_ARGUMENT;
    float w = 0, h = 0;
    if (in_frame() && ImGui::GetCurrentContext()) {
        w = ImGui::GetIO().DisplaySize.x;
        h = ImGui::GetIO().DisplaySize.y;
    } else {
        uint32_t vw = 0, vh = 0;
        vk_extent(&vw, &vh);
        w = static_cast<float>(vw);
        h = static_cast<float>(vh);
    }
    const uint32_t size = out->size;
    *out = scale_now(w, h, g_text_scale.load(std::memory_order_relaxed));
    out->size = size;
    return KILN_OK;
}

KilnResult KILN_CALL t_text(uint32_t style, float x, float y, KilnStr text, float size_units, uint32_t flags, uint32_t layer) {
    if (!std::isfinite(x) || !std::isfinite(y) || !std::isfinite(size_units) || (text.len && !text.ptr)) return KILN_ERR_INVALID_ARGUMENT;
    if (!in_frame() || !ImGui::GetCurrentContext()) return KILN_ERR_WRONG_THREAD;
    if (!text.len) return KILN_OK;
    ImDrawList* d = layer_list(layer);
    if (styled_text(d, style, x, y, text.ptr, text.len, size_units, flags, nullptr, nullptr, striking()) == KILN_OK) return KILN_OK;
    // NONE or a style not available: the current font, white, as kiln.render's plain text
    const float fs = size_units > 0 ? std::min(size_units, 512.0f) : ImGui::GetFontSize();
    d->AddText(ImGui::GetFont(), fs, ImVec2(x, y), IM_COL32_WHITE, text.ptr, text.ptr + text.len);
    if (striking()) strike_lines(d, ImGui::GetFont(), fs, ImVec2(x, y), IM_COL32_WHITE, text.ptr, text.ptr + text.len, 0.0f);
    return KILN_OK;
}

void KILN_CALL t_text_size(uint32_t style, KilnStr text, float size_units, float* w, float* h) {
    if (w) *w = 0;
    if (h) *h = 0;
    if (!in_frame() || !ImGui::GetCurrentContext() || !text.len || !text.ptr || !std::isfinite(size_units)) return;
    if (styled_text(nullptr, style, 0, 0, text.ptr, text.len, size_units, 0, w, h) == KILN_OK) return;
    const float fs = size_units > 0 ? std::min(size_units, 512.0f) : ImGui::GetFontSize();
    const ImVec2 v = ImGui::GetFont()->CalcTextSizeA(fs, FLT_MAX, 0.0f, text.ptr, text.ptr + text.len);
    if (w) *w = v.x;
    if (h) *h = v.y;
}

KilnResult KILN_CALL t_art(uint32_t id, KilnUiArt* out) {
    if (id >= KILN_UI_ART_COUNT) return KILN_ERR_NOT_FOUND;
    if (!overlay_draws()) return KILN_ERR_UNAVAILABLE;
    const char* p = art::kArtPaths[id];
    return art_lookup(p, std::strlen(p), out);
}

KilnResult KILN_CALL t_art_path(KilnStr path, KilnUiArt* out) {
    if (!path.ptr && path.len) return KILN_ERR_INVALID_ARGUMENT;
    if (!overlay_draws()) return KILN_ERR_UNAVAILABLE;
    return art_lookup(path.ptr, path.len, out);
}

KilnResult KILN_CALL t_nine_slice(KilnHandle image, const KilnUiNineSlice* d) {
    if (!d || d->size < sizeof(KilnUiNineSlice)) return KILN_ERR_INVALID_ARGUMENT;
    for (float v : {d->x0, d->y0, d->x1, d->y1, d->u0, d->v0, d->u1, d->v1, d->scale})
        if (!std::isfinite(v)) return KILN_ERR_INVALID_ARGUMENT;
    if (!in_frame() || !ImGui::GetCurrentContext()) return KILN_ERR_WRONG_THREAD;
    uint32_t iw = 0, ih = 0;
    if (!image_size(image, &iw, &ih)) return KILN_ERR_NOT_FOUND;
    ImTextureRef tex;
    if (!image_texture(image, &tex)) return KILN_OK;  // not uploaded yet: its place stays empty this frame
    KilnUiNineSlice s = *d;
    // no border given: an art image's own (the configuration's), unless asked to stretch
    if (!(s.flags & KILN_UI_NINE_STRETCH) && s.border[0] == 0 && s.border[1] == 0 && s.border[2] == 0 && s.border[3] == 0)
        art_border(image, s.border);
    if (s.flags & KILN_UI_NINE_STRETCH) s.border[0] = s.border[1] = s.border[2] = s.border[3] = 0;
    return theme_draw_nine(layer_list(s.layer), tex, static_cast<float>(iw), static_cast<float>(ih), s, nullptr);
}

void KILN_CALL t_preload() {
    if (overlay_draws()) art_preload();
}

KilnResult KILN_CALL t_sound(uint32_t sound) {
    if (sound >= KILN_UI_SOUND_COUNT) return KILN_ERR_NOT_FOUND;
    if (!g_sounds.load(std::memory_order_relaxed) || !overlay_draws()) {
        g_skipped.fetch_add(1, std::memory_order_relaxed);
        return KILN_ERR_UNAVAILABLE;
    }
    const auto* a = audio();
    if (!a) {
        g_skipped.fetch_add(1, std::memory_order_relaxed);
        if (!g_no_audio_said.exchange(true)) logf(KILN_LOG_INFO, "ui: kiln.audio is not there: Kiln's UI sounds are silent");
        return KILN_ERR_UNAVAILABLE;
    }
    KilnAudioPlay req{};
    req.size = sizeof req;
    if (!sound_guid(sound, req.cue)) {
        g_skipped.fetch_add(1, std::memory_order_relaxed);
        return KILN_ERR_UNAVAILABLE;
    }
    {
        const uint64_t hover = static_cast<uint64_t>(std::max(0.0f, base_tokens().motion[KILN_UI_MOTION_HOVER_SOUND_MS]));
        std::lock_guard lk(g_sound_mu);
        if (!g_limiter.play(sound, now_ms(), hover)) {
            g_skipped.fetch_add(1, std::memory_order_relaxed);
            return KILN_OK;  // the cooldown: silent on purpose
        }
    }
    req.scene = KILN_AUDIO_SCENE_UI;
    req.volume = 1.0f;
    if (!a->play(g_owner, &req)) {
        g_skipped.fetch_add(1, std::memory_order_relaxed);
        return KILN_ERR_UNAVAILABLE;
    }
    g_played.fetch_add(1, std::memory_order_relaxed);
    return KILN_OK;
}

KilnResult KILN_CALL t_status(KilnUiThemeStatus* out) {
    if (!out || out->size < sizeof(KilnUiThemeStatus)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof(KilnUiThemeStatus));
    out->size = size;
    art_status(out);
    out->sounds_played = g_played.load(std::memory_order_relaxed);
    out->sounds_skipped = g_skipped.load(std::memory_order_relaxed);
    out->game_fonts = style_game_faces();
    return KILN_OK;
}

KilnResult KILN_CALL t_pad_glyph(uint32_t family, uint32_t button, KilnUiArt* out) {
    if (family == KILN_UI_PAD_CURRENT) family = g_pad_family.load(std::memory_order_relaxed);
    const std::string_view p = art::pad_path(family, button);
    if (p.empty()) return KILN_ERR_NOT_FOUND;
    if (!overlay_draws()) return KILN_ERR_UNAVAILABLE;
    return art_lookup(p.data(), p.size(), out);
}

const KilnUiThemeApi kTable = {
    {sizeof(KilnUiThemeApi), KILN_UI_THEME_VERSION},
    &t_tokens, &t_push_tokens, &t_push_look, &t_pop, &t_set_player, &t_scale, &t_text, &t_text_size, &t_art, &t_art_path,
    &t_nine_slice, &t_preload, &t_sound, &t_status, &t_pad_glyph,
};
static_assert(sizeof(KilnUiThemeApi) == 8 + 15 * sizeof(void*), "every slot is set");

}  // namespace

const KilnUiThemeApi* theme_table() { return &kTable; }

void theme_set_pad_family(uint32_t family) {
    if (family >= KILN_UI_PAD_XBOX && family <= KILN_UI_PAD_FAMILY_COUNT) g_pad_family.store(family, std::memory_order_relaxed);
}

KilnUiTokens theme_tokens_now() { return current(); }

float theme_game_unit_pixels() {
    float w = 1920, h = 1080;
    if (ImGui::GetCurrentContext()) {
        w = ImGui::GetIO().DisplaySize.x;
        h = ImGui::GetIO().DisplaySize.y;
    }
    return scale_now(w, h, g_text_scale.load(std::memory_order_relaxed)).scale;
}

// Inside a game-look window, its own scale where it does not follow the game's UI scale (window_skin.h unit_in_window):
// the widgets, the type styles and the sizes a page passes in units are at the scale the page laid the window out with.
float theme_unit_pixels() { return skin::unit_in_window(theme_game_unit_pixels(), chrome_window_scale()); }

// Dear ImGui's style from the tokens at `scale` pixels per unit: square corners, opaque surfaces, the design's paddings.
void theme_make_style(const KilnUiTokens& t, float scale, float em, ImGuiStyle& st) {
    if (!(em > 0)) em = 1.0f;
    st = ImGuiStyle();
    ImGui::StyleColorsDark(&st);
    const uint32_t* c = t.colors;
    ImVec4* k = st.Colors;
    k[ImGuiCol_Text] = c4(c[KILN_UI_TOKEN_INK]);
    k[ImGuiCol_TextDisabled] = c4(c[KILN_UI_TOKEN_MUTED], 0.75f);
    k[ImGuiCol_WindowBg] = c4(c[KILN_UI_TOKEN_PANEL]);
    k[ImGuiCol_ChildBg] = ImVec4(0, 0, 0, 0);
    k[ImGuiCol_PopupBg] = c4(c[KILN_UI_TOKEN_TOOLTIP]);
    k[ImGuiCol_Border] = c4(c[KILN_UI_TOKEN_EDGE]);
    k[ImGuiCol_BorderShadow] = ImVec4(0, 0, 0, 0);
    k[ImGuiCol_FrameBg] = c4(c[KILN_UI_TOKEN_FIELD]);
    k[ImGuiCol_FrameBgHovered] = c4(c[KILN_UI_TOKEN_HOVER_CONTROL]);
    k[ImGuiCol_FrameBgActive] = c4(c[KILN_UI_TOKEN_SELECTED]);
    k[ImGuiCol_TitleBg] = c4(c[KILN_UI_TOKEN_BAR]);
    k[ImGuiCol_TitleBgActive] = c4(look::mix(c[KILN_UI_TOKEN_BAR], c[KILN_UI_TOKEN_PANEL], 0.45f));
    k[ImGuiCol_TitleBgCollapsed] = c4(c[KILN_UI_TOKEN_BAR]);
    k[ImGuiCol_MenuBarBg] = c4(c[KILN_UI_TOKEN_BAR]);
    k[ImGuiCol_ScrollbarBg] = c4(c[KILN_UI_TOKEN_RAIL]);
    k[ImGuiCol_ScrollbarGrab] = c4(c[KILN_UI_TOKEN_SCROLL_THUMB]);
    k[ImGuiCol_ScrollbarGrabHovered] = c4(c[KILN_UI_TOKEN_SLIDER_FILL]);
    k[ImGuiCol_ScrollbarGrabActive] = c4(c[KILN_UI_TOKEN_GOLD]);
    k[ImGuiCol_CheckMark] = c4(c[KILN_UI_TOKEN_TRIM]);
    k[ImGuiCol_CheckboxSelectedBg] = c4(c[KILN_UI_TOKEN_FIELD]);
    k[ImGuiCol_SliderGrab] = c4(c[KILN_UI_TOKEN_SLIDER_FILL]);
    k[ImGuiCol_SliderGrabActive] = c4(c[KILN_UI_TOKEN_GOLD]);
    k[ImGuiCol_Button] = c4(c[KILN_UI_TOKEN_SELECTED]);
    k[ImGuiCol_ButtonHovered] = c4(look::mix(c[KILN_UI_TOKEN_SELECTED], c[KILN_UI_TOKEN_INK], 0.10f));
    k[ImGuiCol_ButtonActive] = c4(c[KILN_UI_TOKEN_HOVER]);
    k[ImGuiCol_Header] = c4(c[KILN_UI_TOKEN_SELECTED]);
    k[ImGuiCol_HeaderHovered] = c4(c[KILN_UI_TOKEN_HOVER]);
    k[ImGuiCol_HeaderActive] = c4(c[KILN_UI_TOKEN_HOVER_CONTROL]);
    k[ImGuiCol_Separator] = c4(c[KILN_UI_TOKEN_RULE]);
    k[ImGuiCol_SeparatorHovered] = c4(c[KILN_UI_TOKEN_TAB_RULE]);
    k[ImGuiCol_SeparatorActive] = c4(c[KILN_UI_TOKEN_GOLD]);
    k[ImGuiCol_ResizeGrip] = c4(c[KILN_UI_TOKEN_RULE], 0.5f);
    k[ImGuiCol_ResizeGripHovered] = c4(c[KILN_UI_TOKEN_TAB_RULE]);
    k[ImGuiCol_ResizeGripActive] = c4(c[KILN_UI_TOKEN_GOLD]);
    k[ImGuiCol_InputTextCursor] = c4(c[KILN_UI_TOKEN_GOLD]);
    k[ImGuiCol_Tab] = c4(c[KILN_UI_TOKEN_FIELD]);
    k[ImGuiCol_TabHovered] = c4(c[KILN_UI_TOKEN_HOVER]);
    k[ImGuiCol_TabSelected] = c4(c[KILN_UI_TOKEN_SELECTED]);
    k[ImGuiCol_TabSelectedOverline] = c4(c[KILN_UI_TOKEN_TAB_RULE]);
    k[ImGuiCol_TabDimmed] = c4(c[KILN_UI_TOKEN_FIELD]);
    k[ImGuiCol_TabDimmedSelected] = c4(c[KILN_UI_TOKEN_SELECTED]);
    k[ImGuiCol_TabDimmedSelectedOverline] = c4(c[KILN_UI_TOKEN_RULE]);
    k[ImGuiCol_PlotLines] = c4(c[KILN_UI_TOKEN_SUB]);
    k[ImGuiCol_PlotLinesHovered] = c4(c[KILN_UI_TOKEN_GOLD]);
    k[ImGuiCol_PlotHistogram] = c4(c[KILN_UI_TOKEN_SLIDER_FILL]);
    k[ImGuiCol_PlotHistogramHovered] = c4(c[KILN_UI_TOKEN_GOLD]);
    k[ImGuiCol_TableHeaderBg] = c4(c[KILN_UI_TOKEN_RAIL]);
    k[ImGuiCol_TableBorderStrong] = c4(c[KILN_UI_TOKEN_EDGE]);
    k[ImGuiCol_TableBorderLight] = c4(c[KILN_UI_TOKEN_RULE], 0.6f);
    k[ImGuiCol_TableRowBg] = ImVec4(0, 0, 0, 0);
    k[ImGuiCol_TableRowBgAlt] = c4(c[KILN_UI_TOKEN_INK], 0.03f);
    k[ImGuiCol_TextLink] = c4(c[KILN_UI_TOKEN_INFO]);
    k[ImGuiCol_TextSelectedBg] = c4(c[KILN_UI_TOKEN_GOLD], 0.35f);
    k[ImGuiCol_TreeLines] = c4(c[KILN_UI_TOKEN_RULE]);
    k[ImGuiCol_DragDropTarget] = c4(c[KILN_UI_TOKEN_GOLD]);
    k[ImGuiCol_DragDropTargetBg] = c4(c[KILN_UI_TOKEN_GOLD], 0.12f);
    k[ImGuiCol_UnsavedMarker] = c4(c[KILN_UI_TOKEN_EMBER]);
    k[ImGuiCol_NavCursor] = c4(c[KILN_UI_TOKEN_GOLD]);
    k[ImGuiCol_NavWindowingHighlight] = c4(c[KILN_UI_TOKEN_INK], 0.7f);
    k[ImGuiCol_NavWindowingDimBg] = c4(c[KILN_UI_TOKEN_SCRIM]);
    k[ImGuiCol_ModalWindowDimBg] = c4(c[KILN_UI_TOKEN_SCRIM]);
    // sizes in UI units (ScaleAllSizes below makes them pixels)
    const float* m = t.metrics;
    const float corner = m[KILN_UI_METRIC_CORNER_RADIUS];
    st.WindowPadding = ImVec2(m[KILN_UI_METRIC_PANEL_PADDING], m[KILN_UI_METRIC_SPACE_5]);
    st.WindowRounding = st.ChildRounding = st.FrameRounding = st.PopupRounding = st.GrabRounding = st.TabRounding = corner;
    st.ScrollbarRounding = st.ImageRounding = st.SelectableRounding = st.MenuItemRounding = corner;
    st.WindowBorderSize = st.ChildBorderSize = st.PopupBorderSize = st.FrameBorderSize = m[KILN_UI_METRIC_HAIRLINE];
    st.TabBorderSize = 0;
    st.TabBarBorderSize = m[KILN_UI_METRIC_HAIRLINE];
    st.TabBarOverlineSize = m[KILN_UI_METRIC_FOCUS_WIDTH];
    st.WindowTitleAlign = ImVec2(0.0f, 0.5f);
    st.WindowMenuButtonPosition = ImGuiDir_None;
    // a control's height: ImGui's frame is the font's height (the body's em times the font's height in ems) plus the
    // frame padding twice: 47 units
    const KilnUiTypeToken& body = t.type[theme::type_index(KILN_TEXT_STYLE_UI_BODY)];
    const float pad_y = std::max(2.0f, (m[KILN_UI_METRIC_CONTROL_HEIGHT] - body.size * em) * 0.5f);
    st.FramePadding = ImVec2(m[KILN_UI_METRIC_SPACE_3] + 1, pad_y);
    st.ItemSpacing = ImVec2(m[KILN_UI_METRIC_SPACE_3], m[KILN_UI_METRIC_SPACE_2]);
    st.ItemInnerSpacing = ImVec2(m[KILN_UI_METRIC_SPACE_2], m[KILN_UI_METRIC_SPACE_1] + 2);
    st.CellPadding = ImVec2(m[KILN_UI_METRIC_SPACE_3] - 2, m[KILN_UI_METRIC_SPACE_1] + 2);
    st.IndentSpacing = m[KILN_UI_METRIC_SPACE_5];
    st.ScrollbarSize = m[KILN_UI_METRIC_SPACE_4];
    st.ScrollbarPadding = m[KILN_UI_METRIC_HAIRLINE] * 2;
    st.GrabMinSize = m[KILN_UI_METRIC_SPACE_5];
    st.SeparatorTextBorderSize = m[KILN_UI_METRIC_HAIRLINE];
    st.SeparatorTextPadding = ImVec2(m[KILN_UI_METRIC_SPACE_5] - 4, m[KILN_UI_METRIC_SPACE_1] - 1);
    st.ButtonTextAlign = ImVec2(0.5f, 0.5f);
    st.DisabledAlpha = 0.5f;
    // ScaleAllSizes truncates: below scale 1 (1280x720, the Steam Deck's 1280x800: 0.667) a 1-unit line would be 0 and
    // every border, separator and the text cursor vanish. A line the tokens draw stays at least one pixel.
    float* lines[] = {&st.WindowBorderSize, &st.ChildBorderSize, &st.PopupBorderSize, &st.FrameBorderSize, &st.TabBorderSize,
                      &st.TabBarBorderSize, &st.TabBarOverlineSize, &st.SeparatorTextBorderSize, &st.SeparatorSize,
                      &st.InputTextCursorSize, &st.TreeLinesSize, &st.ImageBorderSize, &st.DragDropTargetBorderSize};
    bool drawn[sizeof lines / sizeof lines[0]];
    for (size_t i = 0; i < sizeof lines / sizeof lines[0]; ++i) drawn[i] = *lines[i] > 0;
    st.ScaleAllSizes(scale > 0 ? scale : 1.0f);
    for (size_t i = 0; i < sizeof lines / sizeof lines[0]; ++i)
        if (drawn[i] && *lines[i] < 1) *lines[i] = 1;
    keep_cursor(st, scale > 0 ? scale : 1.0f);
    st.FontSizeBase = body.size * em;
    st.FontScaleDpi = scale > 0 ? scale : 1.0f;
    st.FontScaleMain = t.text_scale;
}

// Adds an image's nine pieces (or one stretched piece) to `d`. quads (may be null): how many were drawn.
KilnResult theme_draw_nine(ImDrawList* d, const ImTextureRef& tex, float iw, float ih, const KilnUiNineSlice& s, int* quads) {
    nine::Input in{};
    in.x0 = s.x0, in.y0 = s.y0, in.x1 = s.x1, in.y1 = s.y1;
    in.tw = iw, in.th = ih;
    if (s.u0 != 0 || s.v0 != 0 || s.u1 != 0 || s.v1 != 0) in.su0 = s.u0, in.sv0 = s.v0, in.su1 = s.u1, in.sv1 = s.v1;
    for (int i = 0; i < 4; ++i) {
        in.border[i] = std::isfinite(s.border[i]) ? s.border[i] : 0;
        in.edge[i] = std::isfinite(s.edge[i]) ? s.edge[i] : 0;
    }
    in.scale = s.scale > 0 ? s.scale : 1.0f;
    in.center = !(s.flags & KILN_UI_NINE_NO_CENTER);
    in.flip_x = (s.flags & KILN_UI_NINE_FLIP_X) != 0;
    in.flip_y = (s.flags & KILN_UI_NINE_FLIP_Y) != 0;
    const nine::Result r = nine::slice(in);
    const ImU32 col = u32(s.tint ? s.tint : 0xffffffffu);
    if (d)
        for (size_t i = 0; i < r.count; ++i) {
            const nine::Quad& q = r.quads[i];
            d->AddImage(tex, ImVec2(q.x0, q.y0), ImVec2(q.x1, q.y1), ImVec2(q.u0, q.v0), ImVec2(q.u1, q.v1), col);
        }
    if (quads) *quads = static_cast<int>(r.count);
    return KILN_OK;
}

}  // namespace kui
