// SPDX-License-Identifier: MIT
// Game-free core for Kiln's creature speech bubbles (1.0, kiln#426):
//   - Localized text catalog fed from kiln.npcspeech::text(tag, json, len)
//   - Active creature Say tracking, native-NPC exclusion, client world position cache, NPC-matching distance & fade
//   - Speech bubble word-wrapping and rounded-box + bottom-pointer geometry
#pragma once

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <functional>
#include <mutex>
#include <string>
#include <string_view>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "nlohmann/json.hpp"

namespace npcspeech::creature_bubble {

// Kiln overlay bubble metrics matching NPC bubble distance & fade behaviour (kiln#426).
inline constexpr float kMaxDistanceMeters = 10.0f;
inline constexpr float kFadeStartMeters = 8.0f;
inline constexpr float kFadeSpeedPerSec = 10.0f;
inline constexpr float kDefaultHeadHeightMeters = 2.15f;
inline constexpr float kMinHeadHeightMeters = 1.2f;
inline constexpr float kMaxHeadHeightMeters = 8.0f;
inline constexpr float kHealthBarHeadMarginMeters = 0.35f;
inline constexpr float kRiderHeadClearanceMeters = 1.65f;
inline constexpr size_t kMaxVisibleBubbles = 16;
inline constexpr float kBaseMaxBubbleWidth = 500.0f;
inline constexpr float kBasePadX = 24.0f;
inline constexpr float kBasePadY = 14.0f;
inline constexpr float kBaseMaxCornerRadius = 24.0f;
inline constexpr float kBaseFontSize = 20.0f;
inline constexpr float kBaseLineSpacing = 4.0f;
inline constexpr float kBaseTailWidth = 14.0f;
inline constexpr float kBaseTailHeight = 9.0f;
inline constexpr float kBaseAnchorLift = 12.0f;
inline constexpr float kBaseViewportMargin = 12.0f;
inline constexpr float kBaseOverlapGap = 8.0f;

// Kiln overlay colours (0xRRGGBBAA with full alpha; scaled by bubble alpha at draw time).
// kiln-game-value: not a game value: Kiln's own overlay palette for creature speech bubbles
inline constexpr uint32_t kColorShadowRgb = 0x080706u;
// kiln-game-value: not a game value: Kiln's own overlay palette for creature speech bubbles
inline constexpr uint32_t kColorBgRgb = 0x161412u;
// kiln-game-value: not a game value: Kiln's own overlay palette for creature speech bubbles
inline constexpr uint32_t kColorBorderRgb = 0xb09872u;
// kiln-game-value: not a game value: Kiln's own overlay palette for creature speech bubbles
inline constexpr uint32_t kColorTextRgb = 0xf4eee0u;

inline uint32_t rgba_with_alpha(uint32_t rgb, float alpha) {
    const float clamped = std::clamp(alpha, 0.0f, 1.0f);
    const uint32_t a = static_cast<uint32_t>(std::lround(clamped * 255.0f)) & 0xffu;
    return (rgb << 8) | a;
}

inline float head_height_for_scale(float scale_y) {
    if (!std::isfinite(scale_y) || scale_y <= 0.0f) return kDefaultHeadHeightMeters;
    return std::clamp(kDefaultHeadHeightMeters * scale_y, kMinHeadHeightMeters, kMaxHeadHeightMeters);
}

// Computes the bubble anchor height above a creature's origin, preferring the game's UiOffsets.healthBarOffset
// when present and lifting cleanly above a mounted rider when one sits on the creature.
inline float head_height_for_entity(float scale_y, bool has_ui_offset, float ui_local_y, float ui_world_y,
                                    bool has_rider, float rider_rel_y) {
    float h = head_height_for_scale(scale_y);
    if (has_ui_offset && std::isfinite(ui_local_y) && std::isfinite(ui_world_y)) {
        const float hb = ui_local_y + ui_world_y;
        if (std::isfinite(hb) && hb > 0.2f && hb < 24.0f) h = hb + kHealthBarHeadMarginMeters;
    }
    if (has_rider && std::isfinite(rider_rel_y) && rider_rel_y > -1.0f && rider_rel_y < 10.0f) {
        h = std::max(h, rider_rel_y + kRiderHeadClearanceMeters);
    }
    return std::clamp(h, kMinHeadHeightMeters, kMaxHeadHeightMeters);
}

inline float distance_alpha(float dist_meters) {
    if (!std::isfinite(dist_meters) || dist_meters < 0.0f || dist_meters >= kMaxDistanceMeters) return 0.0f;
    if (dist_meters <= kFadeStartMeters) return 1.0f;
    return (kMaxDistanceMeters - dist_meters) / (kMaxDistanceMeters - kFadeStartMeters);
}

// Lowercases ASCII language keys (e.g. "DE_DE" -> "de-de").
inline std::string normalize_lang(std::string_view key) {
    std::string out;
    out.reserve(key.size());
    for (char c : key) {
        if (c == '_') c = '-';
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
        if (c != ' ' && c != '\t') out.push_back(c);
    }
    return out;
}

// Stores tag -> language map parsed from kiln.npcspeech::text() JSON payloads.
class TextCatalog {
public:
    bool set(uint32_t tag, std::string_view json) {
        if (!tag || json.empty()) return false;
        std::unordered_map<std::string, std::string> langs;
        try {
            const auto doc = nlohmann::json::parse(json.begin(), json.end());
            if (doc.is_string()) {
                langs["*"] = doc.get<std::string>();
            } else if (doc.is_object()) {
                for (auto it = doc.begin(); it != doc.end(); ++it) {
                    if (it.value().is_string()) {
                        langs[normalize_lang(it.key())] = it.value().get<std::string>();
                    }
                }
            } else {
                return false;
            }
        } catch (...) {
            return false;
        }
        if (langs.empty()) return false;
        std::lock_guard lk(mu_);
        entries_[tag] = std::move(langs);
        return true;
    }

    // Resolves localized text matching UiText.For(): exact key ("de-de"), 2-letter prefix ("de"), "en", "*", first.
    std::string resolve(uint32_t tag, std::string_view language_key) const {
        std::lock_guard lk(mu_);
        const auto it = entries_.find(tag);
        if (it == entries_.end() || it->second.empty()) return {};
        const auto& map = it->second;
        const std::string norm = normalize_lang(language_key);
        if (!norm.empty()) {
            if (const auto exact = map.find(norm); exact != map.end()) return exact->second;
            const size_t dash = norm.find('-');
            if (dash != std::string::npos) {
                const std::string base = norm.substr(0, dash);
                if (const auto p = map.find(base); p != map.end()) return p->second;
            }
            // Match "en" against "en-us" if caller asked "en" or vice versa
            for (const auto& [k, v] : map) {
                if (k.size() > norm.size() && k.compare(0, norm.size(), norm) == 0 && k[norm.size()] == '-') return v;
            }
        }
        if (const auto en = map.find("en"); en != map.end()) return en->second;
        if (const auto en_us = map.find("en-us"); en_us != map.end()) return en_us->second;
        if (const auto star = map.find("*"); star != map.end()) return star->second;
        return map.begin()->second;
    }

    void clear() {
        std::lock_guard lk(mu_);
        entries_.clear();
    }

private:
    mutable std::mutex mu_;
    std::unordered_map<uint32_t, std::unordered_map<std::string, std::string>> entries_;
};

// Decodes one UTF-8 codepoint starting at pos, returning the byte index of the next codepoint (always > pos).
inline size_t next_utf8(std::string_view s, size_t pos, uint32_t& cp) {
    const unsigned char b0 = static_cast<unsigned char>(s[pos]);
    if (b0 < 0x80u) {
        cp = b0;
        return pos + 1;
    }
    if ((b0 & 0xE0u) == 0xC0u && pos + 2 <= s.size()) {
        const unsigned char b1 = static_cast<unsigned char>(s[pos + 1]);
        if ((b1 & 0xC0u) == 0x80u) {
            cp = (static_cast<uint32_t>(b0 & 0x1Fu) << 6) | static_cast<uint32_t>(b1 & 0x3Fu);
            return pos + 2;
        }
    } else if ((b0 & 0xF0u) == 0xE0u && pos + 3 <= s.size()) {
        const unsigned char b1 = static_cast<unsigned char>(s[pos + 1]);
        const unsigned char b2 = static_cast<unsigned char>(s[pos + 2]);
        if ((b1 & 0xC0u) == 0x80u && (b2 & 0xC0u) == 0x80u) {
            cp = (static_cast<uint32_t>(b0 & 0x0Fu) << 12) | (static_cast<uint32_t>(b1 & 0x3Fu) << 6) |
                 static_cast<uint32_t>(b2 & 0x3Fu);
            return pos + 3;
        }
    } else if ((b0 & 0xF8u) == 0xF0u && pos + 4 <= s.size()) {
        const unsigned char b1 = static_cast<unsigned char>(s[pos + 1]);
        const unsigned char b2 = static_cast<unsigned char>(s[pos + 2]);
        const unsigned char b3 = static_cast<unsigned char>(s[pos + 3]);
        if ((b1 & 0xC0u) == 0x80u && (b2 & 0xC0u) == 0x80u && (b3 & 0xC0u) == 0x80u) {
            cp = (static_cast<uint32_t>(b0 & 0x07u) << 18) | (static_cast<uint32_t>(b1 & 0x3Fu) << 12) |
                 (static_cast<uint32_t>(b2 & 0x3Fu) << 6) | static_cast<uint32_t>(b3 & 0x3Fu);
            return pos + 4;
        }
    }
    cp = 0xFFFDu;
    return pos + 1;
}

inline bool is_wrap_space(uint32_t cp) { return cp == ' ' || cp == '\t' || cp == '\r' || cp == 0x3000u; }

// Chinese / Japanese characters wrap without spaces (Korean uses spaces between words and falls back on over-wide words).
inline bool is_cjk_breakable(uint32_t cp) {
    return (cp >= 0x3040u && cp <= 0x30FFu) || (cp >= 0x31F0u && cp <= 0x31FFu) ||
           (cp >= 0x3400u && cp <= 0x4DBFu) || (cp >= 0x4E00u && cp <= 0x9FFFu) ||
           (cp >= 0xF900u && cp <= 0xFAFFu) || (cp >= 0x20000u && cp <= 0x2A6DFu);
}

// Punctuation that should stay attached to the preceding CJK character instead of starting a new line.
inline bool is_no_line_start_punct(uint32_t cp) {
    switch (cp) {
        case 0x3001u: case 0x3002u: case 0x3009u: case 0x300Bu: case 0x300Du: case 0x300Fu: case 0x3011u:
        case 0x3015u: case 0x30FBu: case 0x30FCu: case 0xFF01u: case 0xFF09u: case 0xFF0Cu: case 0xFF0Eu:
        case 0xFF1Au: case 0xFF1Bu: case 0xFF1Fu:
            return true;
        default:
            return false;
    }
}

// Word-wraps UTF-8 text into lines fitting within max_width pixels according to measure_width(line).
// Handles Latin/Cyrillic/Korean spaces, CJK character wrapping (with basic kinsoku), U+3000 spaces, and
// over-wide single tokens broken cleanly on UTF-8 codepoint boundaries.
inline std::vector<std::string> wrap_lines(std::string_view text, float max_width,
                                           const std::function<float(std::string_view)>& measure_width) {
    std::vector<std::string> lines;
    if (text.empty()) return lines;
    const float limit = std::max(max_width, 32.0f);

    auto append_overwide = [&](std::string& current, std::string_view token) {
        size_t p = 0;
        while (p < token.size()) {
            uint32_t cp = 0;
            const size_t next = next_utf8(token, p, cp);
            const std::string_view ch = token.substr(p, next - p);
            if (current.empty()) {
                current.assign(ch);
            } else {
                std::string cand = current;
                cand.append(ch);
                if (measure_width(cand) <= limit) {
                    current = std::move(cand);
                } else {
                    lines.push_back(std::move(current));
                    current.assign(ch);
                }
            }
            p = next;
        }
    };

    struct Unit {
        std::string_view text;
        bool join_space = false;
    };

    size_t pos = 0;
    while (pos <= text.size()) {
        const size_t nl = text.find('\n', pos);
        const std::string_view para =
            nl == std::string_view::npos ? text.substr(pos) : text.substr(pos, nl - pos);
        if (para.empty()) {
            if (nl != std::string_view::npos) lines.emplace_back();
        } else {
            std::vector<Unit> units;
            bool had_space = false;
            size_t i = 0;
            while (i < para.size()) {
                uint32_t cp = 0;
                const size_t next = next_utf8(para, i, cp);
                if (is_wrap_space(cp)) {
                    if (cp != '\r') had_space = true;
                    i = next;
                    continue;
                }
                if (is_cjk_breakable(cp)) {
                    size_t end = next;
                    while (end < para.size()) {
                        uint32_t ncp = 0;
                        const size_t nnext = next_utf8(para, end, ncp);
                        if (!is_no_line_start_punct(ncp)) break;
                        end = nnext;
                    }
                    units.push_back(Unit{para.substr(i, end - i), had_space});
                    had_space = false;
                    i = end;
                    continue;
                }
                size_t end = next;
                while (end < para.size()) {
                    uint32_t ncp = 0;
                    const size_t nnext = next_utf8(para, end, ncp);
                    if (is_wrap_space(ncp) || is_cjk_breakable(ncp)) break;
                    end = nnext;
                }
                units.push_back(Unit{para.substr(i, end - i), had_space});
                had_space = false;
                i = end;
            }

            std::string current;
            for (const auto& u : units) {
                if (current.empty()) {
                    if (measure_width(u.text) <= limit) current.assign(u.text);
                    else append_overwide(current, u.text);
                } else {
                    std::string cand = current;
                    if (u.join_space) cand.push_back(' ');
                    cand.append(u.text);
                    if (measure_width(cand) <= limit) {
                        current = std::move(cand);
                    } else {
                        lines.push_back(std::move(current));
                        current.clear();
                        if (measure_width(u.text) <= limit) current.assign(u.text);
                        else append_overwide(current, u.text);
                    }
                }
            }
            if (!current.empty()) lines.push_back(std::move(current));
        }
        if (nl == std::string_view::npos) break;
        pos = nl + 1;
    }
    return lines;
}

struct BubbleGeometry {
    float x0 = 0, y0 = 0, x1 = 0, y1 = 0;
    float radius = 0;
    float border_thickness = 1.25f;
    float shadow_dx = 2.0f;
    float shadow_dy = 3.0f;
    float tail_left_x = 0, tail_right_x = 0, tail_base_y = 0;
    float tail_tip_x = 0, tail_tip_y = 0;
    bool show_tail = true;
    float font_size = 0;
    float line_height = 0;
    float line_step = 0;
    float text_x = 0;
    float text_y0 = 0;
    std::vector<std::string> lines;
};

// Computes rounded speech bubble box + bottom pointer geometry anchored above (anchor_x, anchor_y).
// ui_scale <= 0 uses the 1920x1080 display ratio; pass KilnUiScale.scale and .text_scale when available.
inline BubbleGeometry layout_bubble(std::string_view text, float anchor_x, float anchor_y, float vp_w, float vp_h,
                                    const std::function<void(std::string_view, float, float&, float&)>& measure,
                                    float ui_scale_in = 0.0f, float text_scale_in = 1.0f) {
    BubbleGeometry g{};
    if (text.empty() || vp_w <= 0.0f || vp_h <= 0.0f) return g;
    const float ui_scale = (std::isfinite(ui_scale_in) && ui_scale_in > 0.0f)
                               ? std::clamp(ui_scale_in, 0.5f, 3.0f)
                               : std::clamp(std::min(vp_w / 1920.0f, vp_h / 1080.0f), 0.65f, 2.0f);
    const float text_scale =
        (std::isfinite(text_scale_in) && text_scale_in > 0.0f) ? std::clamp(text_scale_in, 0.7f, 2.0f) : 1.0f;
    g.font_size = kBaseFontSize * ui_scale * text_scale;
    g.border_thickness = std::max(1.0f, 1.25f * ui_scale);
    g.shadow_dx = 2.0f * ui_scale;
    g.shadow_dy = 3.0f * ui_scale;
    g.show_tail = true;

    const float pad_x = kBasePadX * ui_scale;
    const float pad_y = kBasePadY * ui_scale;
    const float margin = kBaseViewportMargin * ui_scale;
    const float max_box_w = std::min(kBaseMaxBubbleWidth * ui_scale, std::max(120.0f, vp_w - 2.0f * margin));
    const float max_inner_w = std::max(60.0f, max_box_w - 2.0f * pad_x);

    auto measure_w = [&](std::string_view s) {
        float w = 0.0f, h = 0.0f;
        measure(s, g.font_size, w, h);
        return w;
    };
    g.lines = wrap_lines(text, max_inner_w, measure_w);
    if (g.lines.empty()) return g;

    float max_line_w = 0.0f;
    float sample_h = g.font_size;
    for (const auto& line : g.lines) {
        float w = 0.0f, h = 0.0f;
        measure(line.empty() ? std::string_view(" ") : std::string_view(line), g.font_size, w, h);
        if (w > max_line_w) max_line_w = w;
        if (h > sample_h) sample_h = h;
    }
    g.line_height = sample_h;
    g.line_step = sample_h + kBaseLineSpacing * ui_scale;

    const float box_w = std::min(max_box_w, max_line_w + 2.0f * pad_x);
    const float text_block_h = g.lines.size() == 1 ? g.line_height
                                                   : (g.line_height + static_cast<float>(g.lines.size() - 1) * g.line_step);
    const float box_h = text_block_h + 2.0f * pad_y;
    const float tail_w = kBaseTailWidth * ui_scale;
    const float tail_h = kBaseTailHeight * ui_scale;
    const float lift = kBaseAnchorLift * ui_scale;

    g.radius = std::min(std::min(box_w, box_h) * 0.30f, kBaseMaxCornerRadius * ui_scale);
    g.x0 = std::clamp(anchor_x - box_w * 0.5f, margin, std::max(margin, vp_w - margin - box_w));
    g.x1 = g.x0 + box_w;
    g.y1 = std::clamp(anchor_y - lift - tail_h, margin + box_h, std::max(margin + box_h, vp_h - margin - tail_h));
    g.y0 = g.y1 - box_h;

    const float tip_min = g.x0 + g.radius + tail_w * 0.5f;
    const float tip_max = g.x1 - g.radius - tail_w * 0.5f;
    g.tail_tip_x = tip_min <= tip_max ? std::clamp(anchor_x, tip_min, tip_max) : (g.x0 + g.x1) * 0.5f;
    g.tail_left_x = g.tail_tip_x - tail_w * 0.5f;
    g.tail_right_x = g.tail_tip_x + tail_w * 0.5f;
    g.tail_base_y = g.y1 - 1.0f;
    g.tail_tip_y = g.y1 + tail_h;

    g.text_x = (g.x0 + g.x1) * 0.5f;
    g.text_y0 = g.y0 + pad_y;
    return g;
}

// Separates overlapping screen-space bubbles ordered nearest-first: nearer bubbles keep their anchor, farther
// bubbles nudge upward and hide their pointer tail once lifted away from their speaker.
inline void resolve_overlaps(std::vector<BubbleGeometry>& boxes, float vp_h, float ui_scale_in = 1.0f) {
    if (boxes.size() <= 1 || vp_h <= 0.0f) return;
    const float s = (std::isfinite(ui_scale_in) && ui_scale_in > 0.0f) ? std::clamp(ui_scale_in, 0.5f, 3.0f) : 1.0f;
    const float gap = kBaseOverlapGap * s;
    const float margin = kBaseViewportMargin * s;
    const float tail_hide_shift = (kBaseTailHeight + 6.0f) * s;

    for (size_t i = 1; i < boxes.size(); ++i) {
        auto& b = boxes[i];
        const float orig_y0 = b.y0;
        const float box_h = b.y1 - b.y0;
        for (size_t pass = 0; pass < boxes.size(); ++pass) {
            bool moved = false;
            for (size_t j = 0; j < i; ++j) {
                const auto& other = boxes[j];
                if (b.x0 < other.x1 + gap && b.x1 + gap > other.x0 && b.y0 < other.y1 + gap && b.y1 + gap > other.y0) {
                    const float target_y1 = std::max(margin + box_h, other.y0 - gap);
                    const float dy = target_y1 - b.y1;
                    if (dy < -0.5f) {
                        b.y0 += dy;
                        b.y1 += dy;
                        b.text_y0 += dy;
                        b.tail_base_y += dy;
                        b.tail_tip_y += dy;
                        moved = true;
                    }
                }
            }
            if (!moved || b.y0 <= margin + 0.5f) break;
        }
        if (orig_y0 - b.y0 > tail_hide_shift) b.show_tail = false;
    }
}

struct DrawableBubble {
    uint32_t entity = 0;
    uint32_t tag = 0;
    double world_pos[3] = {};
    float alpha = 0.0f;
    float distance = 0.0f;
};

class CreatureBubbleStore {
public:
    bool has_work() const { return has_work_.load(std::memory_order_acquire); }

    void say(uint32_t entity, uint32_t tag, uint32_t ms, uint64_t now_ms) {
        if (!entity) return;
        std::lock_guard lk(mu_);
        if (native_npcs_.count(entity)) return;
        if (!tag || !ms) {
            if (const auto it = entries_.find(entity); it != entries_.end()) {
                it->second.stopping = true;
                it->second.until_ms = now_ms;
            }
            publish_locked();
            return;
        }
        auto& e = entries_[entity];
        e.entity = entity;
        e.tag = tag;
        e.until_ms = now_ms + ms;
        e.stopping = false;
        publish_locked();
    }

    // Marks an entity as a friendly NPC handled by the game's own NpcBubble/BubbleDraw.
    void mark_native_npc(uint32_t entity) {
        if (!entity) return;
        std::lock_guard lk(mu_);
        native_npcs_.insert(entity);
        entries_.erase(entity);
        publish_locked();
    }

    void clear_all() {
        std::lock_guard lk(mu_);
        entries_.clear();
        native_npcs_.clear();
        publish_locked();
    }

    // Returns entities that need a client-world transform/component read on client Post, pruning dead/stale entries.
    std::vector<uint32_t> entities_to_track(uint64_t now_ms) {
        std::lock_guard lk(mu_);
        std::vector<uint32_t> out;
        out.reserve(entries_.size());
        bool pruned = false;
        for (auto it = entries_.begin(); it != entries_.end();) {
            const uint32_t id = it->first;
            const auto& e = it->second;
            if (native_npcs_.count(id)) {
                it = entries_.erase(it);
                pruned = true;
                continue;
            }
            const bool expired = e.stopping || now_ms >= e.until_ms;
            if (expired && (!e.has_pos || e.alpha <= 0.001f || now_ms >= e.until_ms + 2000u)) {
                it = entries_.erase(it);
                pruned = true;
                continue;
            }
            out.push_back(id);
            ++it;
        }
        if (pruned) publish_locked();
        return out;
    }

    void update_entity(uint32_t entity, bool is_native_npc, bool has_pos, const double pos[3], float head_height) {
        std::lock_guard lk(mu_);
        if (is_native_npc) {
            native_npcs_.insert(entity);
            entries_.erase(entity);
            publish_locked();
            return;
        }
        const auto it = entries_.find(entity);
        if (it == entries_.end()) return;
        if (!has_pos) {
            // Despawned or out of streaming range: drop immediately so frame holds and entries never leak.
            entries_.erase(it);
            publish_locked();
            return;
        }
        auto& e = it->second;
        e.has_pos = true;
        e.world_pos[0] = pos[0];
        e.world_pos[1] = pos[1] + head_height;
        e.world_pos[2] = pos[2];
        publish_locked();
    }

    // Steps fade animation and returns the closest kMaxVisibleBubbles visible within kMaxDistanceMeters of viewer_pos,
    // sorted nearest-first with deterministic entity-id tie-breaking.
    std::vector<DrawableBubble> collect_draws(uint64_t now_ms, float dt_sec, const double viewer_pos[3]) {
        std::lock_guard lk(mu_);
        const float dt = std::clamp(std::isfinite(dt_sec) ? dt_sec : 0.016f, 0.0f, 0.25f);
        std::vector<DrawableBubble> out;
        for (auto it = entries_.begin(); it != entries_.end();) {
            auto& e = it->second;
            const bool alive = !e.stopping && now_ms < e.until_ms && e.has_pos;
            const float target = alive ? 1.0f : 0.0f;
            if (e.alpha < target) e.alpha = std::min(target, e.alpha + kFadeSpeedPerSec * dt);
            else if (e.alpha > target) e.alpha = std::max(target, e.alpha - kFadeSpeedPerSec * dt);

            if (!alive && e.alpha <= 0.001f) {
                it = entries_.erase(it);
                continue;
            }
            if (e.has_pos && e.alpha > 0.001f) {
                const double dx = e.world_pos[0] - viewer_pos[0];
                const double dy = e.world_pos[1] - viewer_pos[1];
                const double dz = e.world_pos[2] - viewer_pos[2];
                const float dist = static_cast<float>(std::sqrt(dx * dx + dy * dy + dz * dz));
                const float da = distance_alpha(dist);
                const float final_alpha = e.alpha * da;
                if (final_alpha > 0.005f) {
                    out.push_back(DrawableBubble{
                        e.entity,
                        e.tag,
                        {e.world_pos[0], e.world_pos[1], e.world_pos[2]},
                        final_alpha,
                        dist,
                    });
                }
            }
            ++it;
        }
        std::sort(out.begin(), out.end(), [](const DrawableBubble& a, const DrawableBubble& b) {
            if (a.distance != b.distance) return a.distance < b.distance;
            return a.entity < b.entity;
        });
        if (out.size() > kMaxVisibleBubbles) out.resize(kMaxVisibleBubbles);
        publish_locked();
        return out;
    }

    size_t count() const {
        std::lock_guard lk(mu_);
        return entries_.size();
    }

private:
    struct Entry {
        uint32_t entity = 0;
        uint32_t tag = 0;
        uint64_t until_ms = 0;
        bool stopping = false;
        bool has_pos = false;
        double world_pos[3] = {};
        float alpha = 0.0f;
    };

    void publish_locked() { has_work_.store(!entries_.empty(), std::memory_order_release); }

    mutable std::mutex mu_;
    std::unordered_map<uint32_t, Entry> entries_;
    std::unordered_set<uint32_t> native_npcs_;
    std::atomic<bool> has_work_{false};
};

}  // namespace npcspeech::creature_bubble
