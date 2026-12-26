// SPDX-License-Identifier: MIT
// gate: exempt process plumbing (calls the end functions mods gave share_take; Kiln's own share records, the screen and
// the player's health through other services; no game memory or game function)
// gate: raw-function the casts are of the end functions mods hand to share_take, not of game functions
// kiln.ui.input shares (since 1.0.0, kiln_ui_input.h "Sharing input with the game"): the live shares, their end functions,
// the client world's death watch, and the flags the input paths read. The rules are input_share.h's. Callers: input.cpp
// (the pads' and the mouse's reads, Escape, focus loss), game.cpp (each UI frame: the screen and the world), input_own.cpp
// (the table's members), owner_retire.cpp (a mod that goes).
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <condition_variable>
#include <cstring>
#include <mutex>
#include <vector>

#include "input_share.h"
#include "services/kiln_client_game_input.h"
#include "services/kiln_playerstate.h"
#include "services/kiln_ui.h"
#include "services/kiln_ui_input.h"
#include "ui.h"

namespace kui {

std::atomic<uint32_t> g_share_mode{0};

namespace {

static_assert(share::kLeftStick == KILN_UI_SHARE_LEFT_STICK && share::kRightStick == KILN_UI_SHARE_RIGHT_STICK &&
                  share::kLeftTrigger == KILN_UI_SHARE_LEFT_TRIGGER && share::kRightTrigger == KILN_UI_SHARE_RIGHT_TRIGGER &&
                  share::kMouseLook == KILN_UI_SHARE_MOUSE_LOOK && share::kPad == KILN_UI_SHARE_PAD &&
                  share::kMouse == KILN_UI_SHARE_MOUSE && share::kMovement == KILN_UI_SHARE_MOVEMENT &&
                  share::kEndFocus == KILN_UI_SHARE_END_FOCUS &&
                  share::kEndWorld == KILN_UI_SHARE_END_WORLD && share::kEndScreen == KILN_UI_SHARE_END_SCREEN &&
                  share::kEndDeath == KILN_UI_SHARE_END_DEATH && share::kEndEscape == KILN_UI_SHARE_END_ESCAPE &&
                  share::kEndMenuHeld == KILN_UI_SHARE_END_MENU_HELD,
              "input_share.h's numbers are kiln_ui_input.h's");
static_assert(sizeof(KilnUiShare) == 64 && sizeof(KilnUiShareInfo) == 144 && offsetof(KilnUiShareInfo, age_ms) == 72 &&
                  share::kWhyBytes == sizeof(KilnUiShareInfo::why),
              "kiln_ui_input.h share layout (UiNative.Share, UiNative.ShareInfo)");

std::mutex g_mu;  // g_shares, g_screen, g_due and g_calls
struct Call {
    uint64_t handle = 0;
    DWORD thread = 0;
};
std::vector<share::Ended> g_due;         // ended, their end function not started: share_end and an unload still stop it
std::vector<Call> g_calls;               // end functions running now
std::condition_variable g_call_over;     // one of g_calls returned
thread_local bool t_in_end = false;
share::Table g_shares;
share::Screen g_screen{};
std::atomic<uint32_t> g_count{0};  // g_shares' size (every read path returns at 0)
std::atomic<bool> g_death_watch{false};
std::atomic<bool> g_fault_said{false};

share::Screen screen_of(const KilnUiScreen& s) {
    share::Screen r;
    const int64_t ingame = game_ingame_hud();
    r.world = ingame >= 0 && s.available && s.ui_state == KILN_UI_STATE_PLAY;
    r.play = r.world && s.hud_screen == ingame;
    r.id = (static_cast<uint32_t>(s.ui_state) << 8) | s.hud_screen;
    return r;
}

// The input paths' flags from the table as it is now. Under g_mu.
void publish_locked() {
    g_count.store(static_cast<uint32_t>(g_shares.all().size()), std::memory_order_release);
    const share::Effective e = g_shares.effective(g_screen);
    uint32_t mode = 0;
    if (e.mouse) mode |= g_screen.play ? kShareMouse : kShareHover;
    if (e.whole_pad) mode |= kSharePad;
    if (e.pad || e.look) mode |= kShareFilters;
    g_share_mode.store(mode, std::memory_order_release);
}

bool guarded(KilnUiShareEndFn fn, KilnHandle h, uint32_t why, void* user) {
    __try {
        fn(h, why, user);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// The end functions of the shares that ended in one change(), on the thread that saw it and outside g_mu (a mod's function
// may take a new share, end another or wait for a thread of its own). Each leaves g_due under g_mu just before its call:
// one that share_end or its mod's unload took out by then is never called.
void deliver(const std::vector<share::Ended>& ended) {
    for (const auto& e : ended) {
        logf(KILN_LOG_DEBUG, "ui: input share %llu ended (%u)", static_cast<unsigned long long>(e.handle), e.why);
        if (!e.fn) continue;
        {
            std::lock_guard lk(g_mu);
            if (!std::erase_if(g_due, [&](const share::Ended& d) { return d.handle == e.handle; }) || owner_gone(e.owner)) continue;
            g_calls.push_back({e.handle, GetCurrentThreadId()});
        }
        const bool outer = t_in_end;
        t_in_end = true;
        const bool ok = guarded(reinterpret_cast<KilnUiShareEndFn>(e.fn), e.handle, e.why, e.user);
        t_in_end = outer;
        {
            std::lock_guard lk(g_mu);
            std::erase_if(g_calls, [&](const Call& c) { return c.handle == e.handle; });
        }
        g_call_over.notify_all();
        if (!ok && !g_fault_said.exchange(true))
            logf(KILN_LOG_ERROR, "ui: a kiln.ui.input share's end function faulted; the share had already ended");
    }
}

template <class Change>
void change(Change&& what) {
    std::vector<share::Ended> ended;
    {
        std::lock_guard lk(g_mu);
        what(&ended);
        for (const auto& e : ended)
            if (e.fn) g_due.push_back(e);
        publish_locked();
    }
    deliver(ended);
}

// ---- death: the local player's health in the client world (on the game's main thread, host or joined) ----
const KilnPlayerStateApi* players() {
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

void KILN_CALL on_client_pre(const KilnTickInfo*, void*) {
    if (!g_count.load(std::memory_order_acquire)) return;
    const KilnPlayerStateApi* p = players();
    if (!p) return;
    const KilnEntity me = p->local_player();
    if (!me) return;
    KilnPlayerSnapshot snap{};
    snap.size = sizeof snap;
    if (p->scan(&me, 1, KILN_PLAYERSTATE_WANT_VITALS, &snap) != KILN_OK) return;
    if (!snap.has_vitals || !snap.health_max || snap.health) return;
    change([](std::vector<share::Ended>* out) { g_shares.died(out); });
}

// Subscribed at the first share: a game without one never runs it.
void watch_death() {
    bool expected = false;
    if (!g_death_watch.compare_exchange_strong(expected, true)) return;
    KilnHandle h = 0;
    if (!g_api || !g_api->subscribe_world_tick ||
        g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &h) != KILN_OK)
        logf(KILN_LOG_WARN, "ui: input shares can't watch for the player's death here (no client world tick)");
}

share::Values values_of(const KilnUiShare& s) {
    return {s.left_x, s.left_y, s.right_x, s.right_y, s.left_trigger, s.right_trigger, s.mouse_look, s.move_x, s.move_y};
}

// Movement is written by kiln.client.game_input: its movement() puts its hooks in at the first use, and says whether this
// build has the movement stick. Never called under g_mu (the service has its own locks).
bool movement_ready() {
    if (!g_api || !g_api->service) return false;
    const auto* t = static_cast<const KilnClientGameInputApi*>(
        g_api->service(KilnStr{KILN_CLIENT_GAME_INPUT_SERVICE, sizeof(KILN_CLIENT_GAME_INPUT_SERVICE) - 1}, 1));
    if (!t || t->header.size < offsetof(KilnClientGameInputApi, movement) + sizeof(t->movement) || !t->movement) return false;
    KilnGameInputMovement m{};
    m.size = sizeof m;
    return t->movement(&m) == KILN_OK;
}

KilnResult read_share(const KilnUiShare* in, KilnUiShare* out) {
    if (!in || in->size < sizeof(KilnUiShare)) return KILN_ERR_INVALID_ARGUMENT;
    std::memcpy(out, in, sizeof *out);
    if (out->reserved || (out->why.len && !out->why.ptr) || !share::valid(out->what, values_of(*out))) return KILN_ERR_INVALID_ARGUMENT;
    return KILN_OK;
}

}  // namespace

// ---- input.cpp, game.cpp, owner_retire.cpp ----
void share_frame(const KilnUiScreen& screen) {
    // nothing runs until a mod takes a share: share_take reads the screen itself
    if (!g_count.load(std::memory_order_acquire)) return;
    const share::Screen now = screen_of(screen);
    const uint32_t gen = own_world_generation();
    change([&](std::vector<share::Ended>* out) {
        g_screen = now;
        g_shares.frame(now, gen, out);
    });
}

void share_focus_lost() {
    if (!g_count.load(std::memory_order_acquire)) return;
    change([](std::vector<share::Ended>* out) { g_shares.focus_lost(out); });
}

bool share_escape() {
    if (!(g_share_mode.load(std::memory_order_acquire) & (kShareMouse | kShareHover))) return false;
    bool took = false;
    change([&](std::vector<share::Ended>* out) { took = g_shares.escape(out); });
    return took;
}

void share_menu_held() {
    change([](std::vector<share::Ended>* out) { g_shares.menu_held(out); });
}

share::Effective share_effective() {
    if (!g_count.load(std::memory_order_acquire)) return {};
    std::lock_guard lk(g_mu);
    return g_shares.effective(g_screen);
}

// Never waits (ui.h, owner_retire.cpp): an end function that runs now ends on its own, and none starts after this.
void share_owner_retired(KilnOwner owner) {
    std::lock_guard lk(g_mu);
    g_shares.owner_gone(owner);
    std::erase_if(g_due, [&](const share::Ended& e) { return e.owner == owner; });
    publish_locked();
}

// ---- the table's members ----
KilnResult share_take(KilnOwner owner, const KilnUiShare* share_in, KilnUiShareEndFn end, void* user, KilnHandle* out) {
    if (out) *out = 0;
    KilnUiShare s{};
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    if (const KilnResult rc = read_share(share_in, &s); rc != KILN_OK) return rc;
    if (!g_api || !g_api->side || g_api->side() != KILN_SIDE_CLIENT) return KILN_ERR_UNAVAILABLE;
    if ((s.what & share::kMouse) && !overlay_draws()) return KILN_ERR_UNAVAILABLE;  // no cursor to draw
    if ((s.what & share::kMovement) && !movement_ready()) return KILN_ERR_UNAVAILABLE;
    KilnUiScreen screen{};
    screen.size = sizeof screen;
    if (game_screen(&screen) != KILN_OK) return KILN_ERR_UNAVAILABLE;
    const uint32_t gen = own_world_generation();
    const KilnHandle h = next_handle();
    share::Take took;
    {
        std::lock_guard lk(g_mu);
        if (owner_gone(owner)) return KILN_ERR_REVOKED;
        g_screen = screen_of(screen);
        took = g_shares.take(h, owner, s.what, values_of(s), s.why.ptr, s.why.len, reinterpret_cast<uintptr_t>(end), user,
                             g_screen, gen, input_focused(), now_ms());
        publish_locked();
    }
    switch (took) {
        case share::Take::Ok: break;
        case share::Take::Invalid: return KILN_ERR_INVALID_ARGUMENT;
        case share::Take::Full: return KILN_ERR_BUFFER_TOO_SMALL;
        case share::Take::NotInWorld:
        case share::Take::Unfocused: return KILN_ERR_UNAVAILABLE;
    }
    watch_death();
    *out = h;
    return KILN_OK;
}

KilnResult share_set(KilnHandle h, const KilnUiShare* values) {
    KilnUiShare s{};
    if (const KilnResult rc = read_share(values, &s); rc != KILN_OK) return rc;
    if ((s.what & share::kMouse) && !overlay_draws()) return KILN_ERR_UNAVAILABLE;
    if ((s.what & share::kMovement) && !movement_ready()) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lk(g_mu);
    if (!g_shares.set(h, s.what, values_of(s), g_screen)) return KILN_ERR_NOT_FOUND;
    publish_locked();
    return KILN_OK;
}

KilnResult share_release(KilnHandle h) {
    std::unique_lock lk(g_mu);
    if (g_shares.release(h)) {
        publish_locked();
        return KILN_OK;
    }
    // It ended on its own just now. Its end function: taken back when it has not started; when it runs on another thread,
    // over before this returns, so what `user` points at can go. Not from inside a callback, which would wait for itself.
    if (std::erase_if(g_due, [&](const share::Ended& e) { return e.handle == h; })) return KILN_ERR_NOT_FOUND;
    if (!t_in_end && !t_callback)
        g_call_over.wait(lk, [&] {
            return std::none_of(g_calls.begin(), g_calls.end(),
                                [&](const Call& c) { return c.handle == h && c.thread != GetCurrentThreadId(); });
        });
    return KILN_ERR_NOT_FOUND;
}

KilnResult share_list(KilnUiShareInfo* out, uint32_t item_size, uint32_t cap, uint32_t* count) {
    if (!count || (cap && (!out || item_size < sizeof(KilnUiShareInfo)))) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(g_mu);
    const uint64_t now = now_ms();
    uint32_t n = 0;
    for (const auto& e : g_shares.all()) {
        if (n < cap) {
            KilnUiShareInfo info{};
            info.size = sizeof info;
            info.what = e.what;
            info.deciding = g_shares.deciding(e.handle, g_screen);
            info.flags = !g_screen.play && (e.what & share::kFilters) ? uint32_t{KILN_UI_SHARE_SUSPENDED} : 0u;
            info.handle = e.handle;
            info.owner = e.owner;
            info.left_x = e.v.left_x;
            info.left_y = e.v.left_y;
            info.right_x = e.v.right_x;
            info.right_y = e.v.right_y;
            info.left_trigger = e.v.left_trigger;
            info.right_trigger = e.v.right_trigger;
            info.mouse_look = e.v.mouse_look;
            info.move_x = e.v.move_x;
            info.move_y = e.v.move_y;
            info.age_ms = now - e.born_ms;
            std::memcpy(info.why, e.why.data(), e.why.size());  // shorter than why: input_share.h clips it
            std::memcpy(reinterpret_cast<uint8_t*>(out) + static_cast<size_t>(n) * item_size, &info, sizeof info);
        }
        ++n;
    }
    *count = n;
    return KILN_OK;
}

KilnResult share_movement(float* out_xy) {
    if (!out_xy) return KILN_ERR_INVALID_ARGUMENT;
    const share::Effective e = share_effective();
    if (!e.move) return KILN_ERR_NOT_FOUND;
    out_xy[0] = e.v.move_x;
    out_xy[1] = e.v.move_y;
    return KILN_OK;
}

}  // namespace kui
