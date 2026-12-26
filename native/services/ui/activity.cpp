// SPDX-License-Identifier: MIT
// gate: binder localUi (what this client's player is doing: screens, text input, menu tab, world loading; reads only)
// gate: raw-function resolves the non-function global data pointer ui/Root via api->symbol
// kiln.ui.activity (kiln_ui_activity.h): what the player of this client is doing, as one answer.
//
// Idle until a mod reads it: no hook, no world tick, no lookup. The first read subscribes the client world's Pre (the
// game's main thread) and the UI command loop (the one place that hands over the application object), and from then on
// each step samples what the screen snapshot does not say: whether the player is dead, whether a text field of the game
// has the keyboard, which tab of the tabbed menu shows, and the game's "ready for gameplay" mark.
//
// The last three reads are the ones GreeneyeDS's mods do (MIT, Copyright (c) 2026 Greeneye0): the UI root's text field
// flag and menu tab byte (Deshrouded, menu.h) and the game client's area-ready latch (Hollow Halls Progression).
// Feature ui.activity_game; sigdb/symbols/client.d/ui-activity.json.
#include <windows.h>

#include <atomic>
#include <cstddef>
#include <cstring>
#include <mutex>

#include "activity_core.h"
#include "game_functions/ui.g.h"
#include "hud_screens.h"
#include "kiln_game_enum.hpp"
#include "services/kiln_playerstate.h"
#include "ui.h"

namespace kui {
namespace {

namespace gf = kiln::gate::functions;
using activity::Screen;
using activity::Tri;

struct Places {
    uintptr_t root = 0;  // the game's UI root (a global pointer)
    int64_t owner = 0;   // *root + owner -> the UI owner
    int64_t text_input = 0, menu_tab = 0;
    int64_t client_host = 0, host_client = 0, area_ready = 0;  // application -> game client -> the byte
} P;

std::mutex g_arm_mu;
std::atomic<bool> g_armed{false};
std::atomic<uintptr_t> g_app{0};
std::atomic<uint32_t> g_session{0};  // the client world the sample below is of; 0 = none
std::atomic<uint8_t> g_dead{0}, g_game_text{0}, g_map_tab{0}, g_area{0};  // activity::Tri
// keen::HudScreenType numbers, by name; -1: not read, or not on this build
std::atomic<int64_t> g_hud_ingame_n{-1}, g_hud_map_n{-1}, g_hud_tabbed_n{-1}, g_hud_noui_n{-1};

template <typename T>
bool peek(uintptr_t a, T& out) {
    if (a < 0x10000) return false;
    __try {
        out = *reinterpret_cast<const T*>(a);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

const KilnPlayerStateApi* player_table() {
    static std::atomic<const KilnPlayerStateApi*> table{nullptr};
    const KilnPlayerStateApi* t = table.load(std::memory_order_acquire);
    if (t || !g_api || !g_api->service) return t;
    t = static_cast<const KilnPlayerStateApi*>(
        g_api->service(KilnStr{KILN_PLAYERSTATE_SERVICE, sizeof(KILN_PLAYERSTATE_SERVICE) - 1}, 1));
    if (!t || t->header.size < offsetof(KilnPlayerStateApi, local_player) + sizeof(t->local_player) || !t->scan || !t->local_player)
        return nullptr;
    table.store(t, std::memory_order_release);
    return t;
}

Tri sample_dead() {
    const KilnPlayerStateApi* p = player_table();
    if (!p) return Tri::Unknown;
    const KilnEntity me = p->local_player();
    if (!me) return Tri::Unknown;
    KilnPlayerSnapshot snap{};
    snap.size = sizeof snap;
    if (p->scan(&me, 1, KILN_PLAYERSTATE_WANT_VITALS, &snap) != KILN_OK) return Tri::Unknown;
    if (!snap.has_vitals || !snap.health_max) return Tri::Unknown;
    return snap.health ? Tri::No : Tri::Yes;
}

void KILN_CALL on_step(const KilnTickInfo*, void*) {
    KilnSessionInfo session{};
    session.size = sizeof session;
    if (!g_api->session || g_api->session(&session) != KILN_OK) return;

    Tri text = Tri::Unknown, tab = Tri::Unknown, area = Tri::Unknown;
    uintptr_t root = 0, owner = 0, vtable = 0;
    if (P.root && peek(P.root, root) && root && peek(root + static_cast<uintptr_t>(P.owner), owner) && owner &&
        peek(owner, vtable) && vtable) {
        uint8_t b = 0;
        if (P.text_input && peek(owner + static_cast<uintptr_t>(P.text_input), b) && b <= 1) text = b ? Tri::Yes : Tri::No;
        // the tabbed menu's tab: 1 is the map
        if (P.menu_tab && peek(owner + static_cast<uintptr_t>(P.menu_tab), b) && b < 16) tab = b == 1 ? Tri::Yes : Tri::No;
    }
    const uintptr_t app = g_app.load(std::memory_order_acquire);
    uintptr_t host = 0, client = 0;
    if (app && P.area_ready && peek(app + static_cast<uintptr_t>(P.client_host), host) && host &&
        peek(host + static_cast<uintptr_t>(P.host_client), client) && client) {
        uint8_t b = 0;
        if (peek(client + static_cast<uintptr_t>(P.area_ready), b) && b <= 1) area = b ? Tri::Yes : Tri::No;
    }
    g_dead.store(static_cast<uint8_t>(sample_dead()), std::memory_order_relaxed);
    g_game_text.store(static_cast<uint8_t>(text), std::memory_order_relaxed);
    g_map_tab.store(static_cast<uint8_t>(tab), std::memory_order_relaxed);
    g_area.store(static_cast<uint8_t>(area), std::memory_order_relaxed);
    g_session.store(session.sessions[KILN_WORLD_CLIENT], std::memory_order_release);
}

void resolve_places() {
    const auto cst = [](const char* n, int64_t* out) {
        return g_api->constant && g_api->constant(KilnStr{n, static_cast<uint32_t>(std::strlen(n))}, out) == KILN_OK;
    };
    uintptr_t root = 0;
    int64_t owner = 0;
    static constexpr char kRoot[] = "ui/Root";
    if (g_api->symbol && g_api->symbol(KilnStr{kRoot, sizeof(kRoot) - 1}, &root) == KILN_OK && cst("ui/root.owner", &owner)) {
        P.root = root;
        P.owner = owner;
        if (!cst("ui/owner.text_input", &P.text_input)) P.text_input = 0;
        if (!cst("ui/owner.menu_tab", &P.menu_tab)) P.menu_tab = 0;
    }
    if (!cst("clientitems/app.client_host", &P.client_host) || !cst("clientitems/host.client", &P.host_client) ||
        !cst("ui/client.area_ready", &P.area_ready))
        P.area_ready = 0;
    if (!P.text_input) logf(KILN_LOG_WARN, "ui: activity: the game's text fields cannot be read on this game build");
    if (!P.area_ready) logf(KILN_LOG_WARN, "ui: activity: the game's area-ready mark cannot be read on this game build");
}

void hud_numbers() {
    if (g_hud_ingame_n.load(std::memory_order_relaxed) >= 0 && g_hud_map_n.load(std::memory_order_relaxed) >= 0 &&
        g_hud_tabbed_n.load(std::memory_order_relaxed) >= 0)
        return;
    const KilnTypesApi* types = kiln::game_enum::types(g_api);
    g_hud_ingame_n.store(kiln::game_enum::value(types, hud_screens::kType, "InGame"), std::memory_order_relaxed);
    g_hud_map_n.store(kiln::game_enum::value(types, hud_screens::kType, "Map"), std::memory_order_relaxed);
    g_hud_tabbed_n.store(kiln::game_enum::value(types, hud_screens::kType, "InGameMenu"), std::memory_order_relaxed);
    g_hud_noui_n.store(kiln::game_enum::value(types, hud_screens::kType, "NoUi"), std::memory_order_relaxed);
}

// The first read, once: the client step and the UI command loop.
void arm() {
    if (g_armed.load(std::memory_order_acquire)) return;
    std::lock_guard lk(g_arm_mu);
    if (g_armed.load(std::memory_order_relaxed)) return;
    resolve_places();
    if (P.area_ready) {
        auto sub = gf::ui::commandLoop::before(
            g_owner,
            [](const gf::ui::commandLoop::BeforeEvent& ev) {
                g_app.store(reinterpret_cast<uintptr_t>(ev.application), std::memory_order_release);
            },
            0);
        if (sub)
            (void)sub.detach();  // for the process's life, as kiln.items' own: revoked with the owner
        else
            logf(KILN_LOG_WARN, "ui: activity: the UI command loop cannot be watched: the area-ready mark stays unknown");
    }
    KilnHandle h = 0;
    if (!g_api->subscribe_world_tick ||
        g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_step, nullptr, &h) != KILN_OK)
        logf(KILN_LOG_WARN, "ui: activity: no client world tick: a player in the world reads as unknown");
    g_armed.store(true, std::memory_order_release);
}

KilnResult KILN_CALL t_read(KilnUiActivity* out) {
    if (!out || out->size < sizeof(KilnUiActivity)) return KILN_ERR_INVALID_ARGUMENT;
    out->kind = KILN_UI_ACTIVITY_UNKNOWN;
    out->area_loaded = KILN_UI_AREA_UNKNOWN;
    out->reserved[0] = out->reserved[1] = 0;
    if (!g_api || !g_api->side || g_api->side() != KILN_SIDE_CLIENT) return KILN_ERR_UNAVAILABLE;
    KilnUiScreen screen{};
    screen.size = sizeof screen;
    if (game_screen(&screen) != KILN_OK) return KILN_ERR_UNAVAILABLE;
    arm();
    if (!screen.available) return KILN_OK;
    hud_numbers();

    activity::Facts f;
    f.ui_state = screen.ui_state;
    const int64_t hud = screen.hud_screen, ingame = g_hud_ingame_n.load(std::memory_order_relaxed),
                  map = g_hud_map_n.load(std::memory_order_relaxed), tabbed = g_hud_tabbed_n.load(std::memory_order_relaxed);
    // no screen (the game's 0) and the hidden-interface screen are play, as Kiln.Ui's ScreenKind has them
    f.screen = ingame < 0 || map < 0 || tabbed < 0                                    ? Screen::Unknown
               : hud == 0 || hud == ingame || hud == g_hud_noui_n.load(std::memory_order_relaxed) ? Screen::Hud
               : hud == map                                                           ? Screen::Map
               : hud == tabbed                                                        ? Screen::Tabbed
                                                                                      : Screen::Other;
    f.kiln_ui = g_menu_open.load() || capturing();
    f.kiln_text = g_text_input.load();

    // what was sampled holds for the client world it was sampled in: leaving a world empties it
    KilnSessionInfo session{};
    session.size = sizeof session;
    const bool sampled = g_api->session && g_api->session(&session) == KILN_OK && session.worlds[KILN_WORLD_CLIENT] &&
                         g_session.load(std::memory_order_acquire) == session.sessions[KILN_WORLD_CLIENT];
    if (sampled) {
        f.dead = static_cast<Tri>(g_dead.load(std::memory_order_relaxed));
        f.game_text = static_cast<Tri>(g_game_text.load(std::memory_order_relaxed));
        f.map_tab = static_cast<Tri>(g_map_tab.load(std::memory_order_relaxed));
        f.area = static_cast<Tri>(g_area.load(std::memory_order_relaxed));
    }
    out->kind = activity::classify(f);
    out->area_loaded = activity::area_value(f.area);
    return KILN_OK;
}

const KilnUiActivityApi kActivityTable = {{sizeof(KilnUiActivityApi), KILN_UI_ACTIVITY_VERSION}, &t_read};

}  // namespace

const KilnUiActivityApi* activity_table() { return &kActivityTable; }

}  // namespace kui
