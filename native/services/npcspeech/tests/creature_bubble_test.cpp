// SPDX-License-Identifier: MIT
// Host unit tests for kiln.npcspeech's creature speech bubbles (creature_bubble_core.h, 1.0, kiln#426).
#include <cassert>
#include <cmath>
#include <cstdio>

#include "creature_bubble_core.h"

namespace cb = npcspeech::creature_bubble;

namespace {

void test_text_catalog_localization() {
    cb::TextCatalog cat;
    assert(cat.set(10u, R"({"en":"Charge!","de":"Angriff!","*":"Fallback"})"));
    assert(cat.resolve(10u, "de-de") == "Angriff!");
    assert(cat.resolve(10u, "DE_DE") == "Angriff!");
    assert(cat.resolve(10u, "de") == "Angriff!");
    assert(cat.resolve(10u, "en-us") == "Charge!");
    assert(cat.resolve(10u, "fr-fr") == "Charge!");  // falls back to en before *

    assert(cat.set(11u, R"({"fr":"Salut","*":"Default"})"));
    assert(cat.resolve(11u, "fr-fr") == "Salut");
    assert(cat.resolve(11u, "es-es") == "Default");  // no en -> falls back to *

    assert(cat.set(12u, R"("Plain string")"));
    assert(cat.resolve(12u, "en-us") == "Plain string");

    assert(!cat.set(13u, "not-json"));
    assert(cat.resolve(99u, "en-us").empty());
}

void test_distance_and_head_height() {
    assert(std::fabs(cb::distance_alpha(0.0f) - 1.0f) < 1e-4f);
    assert(std::fabs(cb::distance_alpha(8.0f) - 1.0f) < 1e-4f);
    assert(std::fabs(cb::distance_alpha(9.0f) - 0.5f) < 1e-4f);
    assert(cb::distance_alpha(10.0f) == 0.0f);
    assert(cb::distance_alpha(15.0f) == 0.0f);

    assert(std::fabs(cb::head_height_for_scale(1.0f) - cb::kDefaultHeadHeightMeters) < 1e-4f);
    assert(cb::head_height_for_scale(0.1f) == cb::kMinHeadHeightMeters);
    assert(cb::head_height_for_scale(10.0f) == cb::kMaxHeadHeightMeters);
}

void test_layout_and_wrapping() {
    auto measure = [](std::string_view s, float size, float& w, float& h) {
        w = static_cast<float>(s.size()) * (size * 0.55f);
        h = size;
    };
    const auto g = cb::layout_bubble(
        "The Vukah chieftain roars across the valley and calls for reinforcements!", 960.0f, 500.0f, 1920.0f, 1080.0f,
        measure);
    assert(g.lines.size() >= 2);
    assert(g.x0 >= 0.0f && g.x1 <= 1920.0f);
    assert(g.y0 >= 0.0f && g.y1 < 500.0f);
    assert(g.tail_tip_y > g.y1);
    assert(g.tail_tip_x >= g.x0 && g.tail_tip_x <= g.x1);

    // Clamping near left viewport edge keeps bubble inside viewport
    const auto edge = cb::layout_bubble("Short", 5.0f, 300.0f, 1920.0f, 1080.0f, measure);
    assert(edge.x0 >= cb::kBaseViewportMargin - 1e-3f);
    assert(edge.tail_tip_x >= edge.x0);
}

void test_store_lifecycle_fade_and_native_exclusion() {
    cb::CreatureBubbleStore store;
    assert(!store.has_work());

    // Hostile creature 501 says a line for 4000 ms
    store.say(501u, 10u, 4000u, 1000u);
    assert(store.has_work());
    auto to_track = store.entities_to_track(1000u);
    assert(to_track.size() == 1 && to_track[0] == 501u);

    const double pos[3] = {10.0, 20.0, 30.0};
    store.update_entity(501u, false, true, pos, 2.15f);

    // Viewer 5 m away -> visible and fades in smoothly
    const double viewer_near[3] = {15.0, 22.15, 30.0};
    auto draws = store.collect_draws(1050u, 0.05f, viewer_near);
    assert(draws.size() == 1);
    assert(draws[0].entity == 501u && draws[0].tag == 10u);
    assert(std::fabs(draws[0].alpha - 0.5f) < 1e-3f);
    assert(std::fabs(draws[0].world_pos[1] - 22.15) < 1e-6);

    draws = store.collect_draws(1150u, 0.1f, viewer_near);
    assert(draws.size() == 1 && std::fabs(draws[0].alpha - 1.0f) < 1e-3f);

    // Viewer 12 m away -> out of NPC bubble range (10 m)
    const double viewer_far[3] = {22.0, 22.15, 30.0};
    draws = store.collect_draws(1200u, 0.05f, viewer_far);
    assert(draws.empty());

    // Expire past 5000 ms -> fades out smoothly and prunes
    draws = store.collect_draws(5050u, 0.05f, viewer_near);
    assert(draws.size() == 1 && draws[0].alpha < 0.6f);
    draws = store.collect_draws(5200u, 0.1f, viewer_near);
    assert(draws.empty());
    assert(!store.has_work());

    // Friendly NPC marked native -> never draws overlay bubble
    store.say(77u, 10u, 4000u, 6000u);
    store.mark_native_npc(77u);
    assert(!store.has_work());
    store.say(77u, 10u, 4000u, 6100u);
    assert(!store.has_work());

    // StopSaying fades out cleanly
    store.say(502u, 10u, 5000u, 7000u);
    store.update_entity(502u, false, true, pos, 2.0f);
    draws = store.collect_draws(7100u, 0.2f, viewer_near);
    assert(draws.size() == 1);
    store.say(502u, 0u, 0u, 7150u);
    draws = store.collect_draws(7300u, 0.2f, viewer_near);
    assert(draws.empty() && !store.has_work());

    // Despawned / unstreamed creature clears immediately so has_work() does not stay stuck true.
    store.say(503u, 10u, 5000u, 8000u);
    assert(store.has_work());
    store.update_entity(503u, false, false, nullptr, 0.0f);
    assert(!store.has_work());
}

void test_wrap_multilingual_and_long_tokens() {
    // Fake width: 10 px per ASCII byte, 18 px per non-ASCII codepoint (like CJK fullwidth).
    auto utf8_width = [](std::string_view s) {
        float w = 0.0f;
        for (size_t i = 0; i < s.size();) {
            const unsigned char c = static_cast<unsigned char>(s[i]);
            if (c < 0x80) {
                w += 10.0f;
                i += 1;
            } else if ((c & 0xE0) == 0xC0) {
                w += 11.0f;
                i += 2;
            } else if ((c & 0xF0) == 0xE0) {
                w += 18.0f;
                i += 3;
            } else {
                w += 18.0f;
                i += 4;
            }
        }
        return w;
    };
    auto valid_utf8 = [](std::string_view s) {
        for (size_t i = 0; i < s.size();) {
            const unsigned char c = static_cast<unsigned char>(s[i]);
            size_t need = 1;
            if (c < 0x80) need = 1;
            else if ((c & 0xE0) == 0xC0) need = 2;
            else if ((c & 0xF0) == 0xE0) need = 3;
            else if ((c & 0xF8) == 0xF0) need = 4;
            else return false;
            if (i + need > s.size()) return false;
            for (size_t k = 1; k < need; ++k) {
                if ((static_cast<unsigned char>(s[i + k]) & 0xC0) != 0x80) return false;
            }
            i += need;
        }
        return true;
    };

    // Japanese sentence with no ASCII spaces must wrap cleanly without overflowing 160 px.
    const std::string ja = "ヴーカーの族長が谷を越えて援軍を呼んでいる！";
    const auto ja_lines = cb::wrap_lines(ja, 160.0f, utf8_width);
    assert(ja_lines.size() >= 2);
    std::string ja_joined;
    for (const auto& l : ja_lines) {
        assert(valid_utf8(l));
        assert(utf8_width(l) <= 160.0f + 18.0f);  // kinsoku may attach one trailing punctuation mark
        assert(l.rfind("！", 0) != 0);
        ja_joined += l;
    }
    assert(ja_joined == ja);

    // Simplified Chinese with punctuation and ideographic space U+3000.
    const std::string zh = "伏卡酋长在山谷中咆哮，召唤援军！\xE3\x80\x80快退后！";
    const auto zh_lines = cb::wrap_lines(zh, 140.0f, utf8_width);
    assert(zh_lines.size() >= 2);
    for (const auto& l : zh_lines) {
        assert(valid_utf8(l));
        assert(utf8_width(l) <= 140.0f + 18.0f);
    }

    // Cyrillic and Polish preserve valid UTF-8 and wrap cleanly on spaces.
    const auto ru_lines = cb::wrap_lines("Вука рычит в долине и зовет подмогу!", 160.0f, utf8_width);
    assert(ru_lines.size() >= 2);
    for (const auto& l : ru_lines) {
        assert(valid_utf8(l));
        assert(utf8_width(l) <= 160.0f);
    }
    const auto pl_lines = cb::wrap_lines("Żółć gęślą jaźń i bardzo długie zdanie", 160.0f, utf8_width);
    assert(pl_lines.size() >= 2);
    for (const auto& l : pl_lines) {
        assert(valid_utf8(l));
        assert(utf8_width(l) <= 160.0f);
    }

    // Over-wide single token breaks cleanly on UTF-8 codepoint boundaries and stays within limit.
    const std::string long_word = "Donaudampfschifffahrtsgesellschaftskapitän";
    const auto lw_lines = cb::wrap_lines(long_word, 120.0f, utf8_width);
    assert(lw_lines.size() >= 3);
    std::string lw_joined;
    for (const auto& l : lw_lines) {
        assert(valid_utf8(l));
        assert(utf8_width(l) <= 120.0f);
        lw_joined += l;
    }
    assert(lw_joined == long_word);
}

void test_ui_scale_and_text_scale() {
    auto measure = [](std::string_view s, float size, float& w, float& h) {
        w = static_cast<float>(s.size()) * (size * 0.55f);
        h = size;
    };
    const auto base = cb::layout_bubble("Hello", 960.0f, 500.0f, 1920.0f, 1080.0f, measure, 1.0f, 1.0f);
    const auto scaled = cb::layout_bubble("Hello", 960.0f, 500.0f, 1920.0f, 1080.0f, measure, 1.5f, 1.2f);
    assert(std::fabs(scaled.font_size - cb::kBaseFontSize * 1.5f * 1.2f) < 1e-3f);
    assert(scaled.border_thickness > base.border_thickness);
    assert(scaled.shadow_dy > base.shadow_dy);
    assert((scaled.x1 - scaled.x0) > (base.x1 - base.x0));
    assert(scaled.show_tail);
}

void test_head_height_uinoffsets_and_rider() {
    // Fallback without UiOffsets or rider matches scale-based height.
    assert(std::fabs(cb::head_height_for_entity(1.0f, false, 0.0f, 0.0f, false, 0.0f) - cb::kDefaultHeadHeightMeters) < 1e-4f);
    // UiOffsets healthBarOffset lifts bubble slightly above the bar.
    const float ui_h = cb::head_height_for_entity(1.0f, true, 1.6f, 0.25f, false, 0.0f);
    assert(std::fabs(ui_h - (1.6f + 0.25f + cb::kHealthBarHeadMarginMeters)) < 1e-4f);
    // A rider sitting on the creature lifts the bubble above the rider's head.
    const float ridden_h = cb::head_height_for_entity(1.0f, true, 1.4f, 0.0f, true, 1.3f);
    assert(ridden_h >= 1.3f + cb::kRiderHeadClearanceMeters - 1e-4f);
    assert(ridden_h > ui_h);
    // Tall creature already taller than rider keeps its own height.
    const float tall_h = cb::head_height_for_entity(2.5f, true, 5.0f, 0.0f, true, 1.5f);
    assert(std::fabs(tall_h - (5.0f + cb::kHealthBarHeadMarginMeters)) < 1e-4f);
}

void test_many_creatures_sorting_cap_and_overlap_separation() {
    cb::CreatureBubbleStore store;
    const double viewer[3] = {0.0, 2.0, 0.0};
    // 25 creatures at distances 0.5..9.5 m
    for (uint32_t i = 0; i < 25; ++i) {
        const uint32_t id = 1000u + (24u - i);  // insert in reverse distance order
        store.say(id, 10u, 5000u, 1000u);
        const double pos[3] = {0.5 + static_cast<double>(i) * 0.35, 0.0, 0.0};
        store.update_entity(id, false, true, pos, 2.0f);
    }
    const auto draws = store.collect_draws(1200u, 0.2f, viewer);
    assert(draws.size() == cb::kMaxVisibleBubbles);
    for (size_t i = 1; i < draws.size(); ++i) {
        assert(draws[i - 1].distance <= draws[i].distance + 1e-5f);
    }

    // Three bubbles anchored at the exact same screen point must separate vertically without overlapping.
    auto measure = [](std::string_view s, float size, float& w, float& h) {
        w = static_cast<float>(s.size()) * (size * 0.55f);
        h = size;
    };
    std::vector<cb::BubbleGeometry> boxes;
    boxes.push_back(cb::layout_bubble("Nearest creature", 960.0f, 600.0f, 1920.0f, 1080.0f, measure, 1.0f, 1.0f));
    boxes.push_back(cb::layout_bubble("Second creature", 960.0f, 600.0f, 1920.0f, 1080.0f, measure, 1.0f, 1.0f));
    boxes.push_back(cb::layout_bubble("Third creature", 960.0f, 600.0f, 1920.0f, 1080.0f, measure, 1.0f, 1.0f));
    const float first_y0 = boxes[0].y0;
    cb::resolve_overlaps(boxes, 1080.0f, 1.0f);
    assert(std::fabs(boxes[0].y0 - first_y0) < 1e-3f);
    assert(boxes[0].show_tail);
    assert(boxes[1].y1 <= boxes[0].y0);
    assert(boxes[2].y1 <= boxes[1].y0);
    assert(!boxes[1].show_tail);
    assert(!boxes[2].show_tail);
}

}  // namespace

int main() {
    test_text_catalog_localization();
    test_distance_and_head_height();
    test_layout_and_wrapping();
    test_store_lifecycle_fade_and_native_exclusion();
    test_wrap_multilingual_and_long_tokens();
    test_ui_scale_and_text_scale();
    test_head_height_uinoffsets_and_rider();
    test_many_creatures_sorting_cap_and_overlap_separation();
    std::printf("creature_bubble_test: PASS\n");
    return 0;
}
