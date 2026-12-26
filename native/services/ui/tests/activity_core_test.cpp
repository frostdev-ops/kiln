// SPDX-License-Identifier: MIT
// kiln.ui.activity's answer (activity_core.h): which facts give which of the eight, and that a fact Kiln cannot read
// never gives an answer that says the player is free to act.
#include <cstdio>
#include <cstdlib>
#include <initializer_list>

#include "../activity_core.h"

using namespace kui::activity;

#define CHECK(x)                                                      \
    do {                                                              \
        if (!(x)) {                                                   \
            std::fprintf(stderr, "%s:%d: %s\n", __FILE__, __LINE__, #x); \
            std::exit(1);                                             \
        }                                                             \
    } while (0)

namespace {

// In the world with the HUD, everything read and nothing in the way.
Facts playing() {
    Facts f;
    f.ui_state = KILN_UI_STATE_PLAY;
    f.screen = Screen::Hud;
    f.map_tab = f.game_text = f.dead = Tri::No;
    f.area = Tri::Yes;
    return f;
}

}  // namespace

int main() {
    // nothing known at all
    CHECK(classify(Facts{}) == KILN_UI_ACTIVITY_UNKNOWN);

    // outside the world, from the UI state alone
    for (uint8_t s : {KILN_UI_STATE_PRELOAD, KILN_UI_STATE_PREGAME, KILN_UI_STATE_CREDITS}) {
        Facts f;
        f.ui_state = s;
        CHECK(classify(f) == KILN_UI_ACTIVITY_MAIN_MENU);
    }
    for (uint8_t s : {KILN_UI_STATE_LOAD, KILN_UI_STATE_LORE_INTRO, KILN_UI_STATE_LORE_OUTRO}) {
        Facts f;
        f.ui_state = s;
        CHECK(classify(f) == KILN_UI_ACTIVITY_LOADING);
    }
    Facts odd;
    odd.ui_state = 99;  // a state a later build adds
    CHECK(classify(odd) == KILN_UI_ACTIVITY_UNKNOWN);

    CHECK(classify(playing()) == KILN_UI_ACTIVITY_PLAYING);
    Facts f = playing();
    f.area = Tri::No;
    CHECK(classify(f) == KILN_UI_ACTIVITY_LOADING);
    f.dead = Tri::Yes;  // still loading: the character is not there to be anything
    CHECK(classify(f) == KILN_UI_ACTIVITY_LOADING);

    f = playing();
    f.dead = Tri::Yes;
    f.screen = Screen::Other;  // the respawn screen
    CHECK(classify(f) == KILN_UI_ACTIVITY_DEAD);

    f = playing();
    f.game_text = Tri::Yes;
    CHECK(classify(f) == KILN_UI_ACTIVITY_TYPING);
    f = playing();
    f.kiln_text = true;
    f.kiln_ui = true;
    CHECK(classify(f) == KILN_UI_ACTIVITY_TYPING);
    f.kiln_text = false;
    CHECK(classify(f) == KILN_UI_ACTIVITY_MENU);

    f = playing();
    f.screen = Screen::Map;
    CHECK(classify(f) == KILN_UI_ACTIVITY_MAP);
    f.screen = Screen::Tabbed;
    f.map_tab = Tri::Yes;
    CHECK(classify(f) == KILN_UI_ACTIVITY_MAP);
    f.map_tab = Tri::No;
    CHECK(classify(f) == KILN_UI_ACTIVITY_MENU);
    f.map_tab = Tri::Unknown;  // a screen is open either way
    CHECK(classify(f) == KILN_UI_ACTIVITY_MENU);
    f.screen = Screen::Other;
    CHECK(classify(f) == KILN_UI_ACTIVITY_MENU);

    // what cannot be read never says "playing" or "on the map"
    f = playing();
    f.dead = Tri::Unknown;
    CHECK(classify(f) == KILN_UI_ACTIVITY_UNKNOWN);
    f.screen = Screen::Map;
    CHECK(classify(f) == KILN_UI_ACTIVITY_UNKNOWN);
    f = playing();
    f.screen = Screen::Map;
    f.game_text = Tri::Unknown;
    CHECK(classify(f) == KILN_UI_ACTIVITY_UNKNOWN);
    f = playing();
    f.screen = Screen::Unknown;  // the screen's number is not in this build's types
    CHECK(classify(f) == KILN_UI_ACTIVITY_UNKNOWN);
    f = playing();
    f.game_text = Tri::Unknown;  // the HUD has no text field: a build without the flag still says playing
    f.area = Tri::Unknown;
    CHECK(classify(f) == KILN_UI_ACTIVITY_PLAYING);

    CHECK(area_value(Tri::Unknown) == KILN_UI_AREA_UNKNOWN);
    CHECK(area_value(Tri::No) == KILN_UI_AREA_NOT_LOADED);
    CHECK(area_value(Tri::Yes) == KILN_UI_AREA_LOADED);
    std::puts("activity_core_test: ok");
    return 0;
}
