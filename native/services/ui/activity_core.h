// SPDX-License-Identifier: MIT
// kiln.ui.activity's one answer from the facts kiln.ui reads. Pure: no game, no Windows (tests/activity_core_test.cpp).
//
// The rule that shapes it: what Kiln cannot read is unknown, never "no". An answer that says the player is free to act
// (playing, on the map) is given only when Kiln knows the player is alive, and on the map only when it knows that no
// text field of the game has the keyboard.
#ifndef KILN_UI_ACTIVITY_CORE_H
#define KILN_UI_ACTIVITY_CORE_H
#include <cstdint>

#include "services/kiln_ui.h"
#include "services/kiln_ui_activity.h"

namespace kui::activity {

enum class Tri : uint8_t { Unknown, No, Yes };

// The game's screen in play, by the names of keen::HudScreenType.
enum class Screen : uint8_t {
    Unknown,
    Hud,     // InGame: no screen open
    Map,     // Map
    Tabbed,  // InGameMenu: its map tab shows the map without the screen becoming Map
    Other,   // every other screen
};

struct Facts {
    uint8_t ui_state = KILN_UI_STATE_NONE;
    Screen screen = Screen::Unknown;
    Tri map_tab = Tri::Unknown;   // the tabbed menu's map tab
    bool kiln_ui = false;         // a Kiln window or menu has the input
    bool kiln_text = false;       // a Kiln text field has the keyboard
    Tri game_text = Tri::Unknown; // one of the game's text fields has the keyboard
    Tri area = Tri::Unknown;      // the game's "ready for gameplay" mark round the player
    Tri dead = Tri::Unknown;
};

inline uint8_t area_value(Tri area) {
    return area == Tri::Yes ? KILN_UI_AREA_LOADED : area == Tri::No ? KILN_UI_AREA_NOT_LOADED : KILN_UI_AREA_UNKNOWN;
}

inline uint8_t classify(const Facts& f) {
    switch (f.ui_state) {
        case KILN_UI_STATE_PRELOAD:
        case KILN_UI_STATE_PREGAME:
        case KILN_UI_STATE_CREDITS: return KILN_UI_ACTIVITY_MAIN_MENU;
        case KILN_UI_STATE_LOAD:
        case KILN_UI_STATE_LORE_INTRO:
        case KILN_UI_STATE_LORE_OUTRO: return KILN_UI_ACTIVITY_LOADING;
        case KILN_UI_STATE_PLAY: break;
        default: return KILN_UI_ACTIVITY_UNKNOWN;
    }
    if (f.area == Tri::No) return KILN_UI_ACTIVITY_LOADING;
    if (f.dead == Tri::Yes) return KILN_UI_ACTIVITY_DEAD;
    if (f.kiln_text || f.game_text == Tri::Yes) return KILN_UI_ACTIVITY_TYPING;
    if (f.kiln_ui) return KILN_UI_ACTIVITY_MENU;
    const bool map = f.screen == Screen::Map || (f.screen == Screen::Tabbed && f.map_tab == Tri::Yes);
    if (map) {
        // the map has text fields of its own (a pin's name): unknown rather than "nothing is typed"
        if (f.game_text == Tri::Unknown || f.dead == Tri::Unknown) return KILN_UI_ACTIVITY_UNKNOWN;
        return KILN_UI_ACTIVITY_MAP;
    }
    switch (f.screen) {
        case Screen::Hud: return f.dead == Tri::Unknown ? KILN_UI_ACTIVITY_UNKNOWN : KILN_UI_ACTIVITY_PLAYING;
        case Screen::Tabbed:
        case Screen::Other: return KILN_UI_ACTIVITY_MENU;
        default: return KILN_UI_ACTIVITY_UNKNOWN;
    }
}

}  // namespace kui::activity
#endif
