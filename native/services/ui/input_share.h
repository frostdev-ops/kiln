// SPDX-License-Identifier: MIT
// kiln.ui.input shares (since 1.0.0, kiln_ui_input.h "Sharing input with the game"): what a subscriber takes from the
// game's input while a share lives, who wins when two take the same, and what ends one. Plain logic, no Windows;
// tests/input_share_test.cpp checks it on the host. input_share.cpp holds the state and the callbacks, input.cpp applies
// the result to the pads and the mouse.
//
// Rules:
//  - Per channel the newest share that takes it decides; when that one ends, the next newest decides again. PAD (the whole
//    controller) is above every stick and trigger filter: the game sees an idle pad.
//  - Filters (sticks, triggers, mouse look) apply only while the game is in play (the in-game HUD, no game screen). A menu
//    or the map suspends them and they apply again when it closes.
//  - Panels (PAD, MOUSE) belong to the screen they were taken (or added) on: they end when the game's screen changes.
//  - Every share ends when the game window loses the focus, the client world starts or stops, the player dies, or its owner
//    goes. Escape ends the newest MOUSE share; Menu held for a second ends the newest PAD share.
//  - Ownership of a share is never restored after an end: the subscriber takes a new one.
#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <string>
#include <vector>

namespace kui::share {

// what a share takes (kiln_ui_input.h KILN_UI_SHARE_*)
constexpr uint32_t kLeftStick = 1, kRightStick = 2, kLeftTrigger = 4, kRightTrigger = 8, kMouseLook = 16, kPad = 32, kMouse = 64;
constexpr uint32_t kMovement = 128;
constexpr uint32_t kAll = 255;
constexpr uint32_t kFilters = kLeftStick | kRightStick | kLeftTrigger | kRightTrigger | kMouseLook | kMovement;
constexpr uint32_t kPanels = kPad | kMouse;
constexpr uint32_t kPadChannels = kLeftStick | kRightStick | kLeftTrigger | kRightTrigger;

// why a share ended (KILN_UI_SHARE_END_*); kEndNone: it did not
constexpr uint32_t kEndNone = 0, kEndFocus = 1, kEndWorld = 2, kEndScreen = 3, kEndDeath = 4, kEndEscape = 5, kEndMenuHeld = 6;

constexpr size_t kMaxShares = 32;
constexpr uint32_t kWhyBytes = 64;      // the reason text a share keeps, with its terminator
constexpr float kMaxMouseLook = 4.0f;   // mouse look scale: 0 holds the camera, 1 as it is
constexpr uint64_t kMenuHoldMs = 1000;  // Menu (Start) held this long ends the newest PAD share

// The values of a share's channels (a channel not in `what` is ignored): sticks and movement -1..1 (right and up/forward
// positive), triggers 0..1, mouse look a scale.
struct Values {
    float left_x = 0, left_y = 0, right_x = 0, right_y = 0, left_trigger = 0, right_trigger = 0, mouse_look = 0;
    float move_x = 0, move_y = 0;
};

inline bool in(float v, float lo, float hi) { return v >= lo && v <= hi; }  // false for NaN

inline bool valid(uint32_t what, const Values& v) {
    if (!what || (what & ~kAll)) return false;
    if ((what & kLeftStick) && (!in(v.left_x, -1, 1) || !in(v.left_y, -1, 1))) return false;
    if ((what & kRightStick) && (!in(v.right_x, -1, 1) || !in(v.right_y, -1, 1))) return false;
    if ((what & kLeftTrigger) && !in(v.left_trigger, 0, 1)) return false;
    if ((what & kRightTrigger) && !in(v.right_trigger, 0, 1)) return false;
    if ((what & kMouseLook) && !in(v.mouse_look, 0, kMaxMouseLook)) return false;
    if ((what & kMovement) && (!in(v.move_x, -1, 1) || !in(v.move_y, -1, 1))) return false;
    return true;
}

// The game's screen as the rules see it.
struct Screen {
    bool world = false;  // a world is up (the game's UI state PLAY)
    bool play = false;   // ... and no game screen but the in-game HUD
    uint32_t id = 0;     // changes when the screen does (ui_state << 8 | hud_screen)
};

struct Entry {
    uint64_t handle = 0, owner = 0;
    uint32_t what = 0, gen = 0, screen = 0;
    Values v;
    std::string why;
    uintptr_t fn = 0;
    void* user = nullptr;
    uint64_t born_ms = 0;
};

struct Ended {
    uint64_t handle = 0, owner = 0;
    uint32_t why = kEndNone;
    uintptr_t fn = 0;
    void* user = nullptr;
};

// What the pads' and the mouse's read paths apply now.
struct Effective {
    uint32_t pad = 0;      // kPadChannels bits that are replaced (0 while `whole_pad`)
    bool whole_pad = false;
    bool mouse = false;    // the mouse is a panel's
    bool look = false;     // mouse look is scaled by v.mouse_look
    bool move = false;     // movement is v.move_x, v.move_y
    Values v;
    bool any() const { return pad || whole_pad || mouse || look || move; }
};

enum class Take { Ok, Invalid, NotInWorld, Unfocused, Full };

class Table {
public:
    // A new share of `owner`, above every older one. `gen`: the client world's generation; `screen`: the game's screen now.
    Take take(uint64_t handle, uint64_t owner, uint32_t what, const Values& v, const char* why, size_t why_len,
              uintptr_t fn, void* user, const Screen& screen, uint32_t gen, bool focused, uint64_t now_ms) {
        if (!valid(what, v)) return Take::Invalid;
        if (!screen.world) return Take::NotInWorld;
        if (!focused) return Take::Unfocused;
        if (all_.size() >= kMaxShares) return Take::Full;
        Entry e;
        e.handle = handle;
        e.owner = owner;
        e.what = what;
        e.gen = gen;
        e.screen = screen.id;
        e.v = v;
        if (why) e.why.assign(why, clip(why, why_len));
        e.fn = fn;
        e.user = user;
        e.born_ms = now_ms;
        all_.push_back(std::move(e));
        return Take::Ok;
    }

    // New channels and values of a live share; its place in the order stays. A panel it did not have belongs to the screen
    // open now. False: no such share.
    bool set(uint64_t handle, uint32_t what, const Values& v, const Screen& screen) {
        for (auto& e : all_)
            if (e.handle == handle) {
                if (what & kPanels & ~e.what) e.screen = screen.id;
                e.what = what;
                e.v = v;
                return true;
            }
        return false;
    }

    // The owner gives it back. No callback.
    bool release(uint64_t handle) {
        return std::erase_if(all_, [&](const Entry& e) { return e.handle == handle; }) != 0;
    }

    // The owner is gone (its mod unloaded): its shares go without a callback.
    size_t owner_gone(uint64_t owner) {
        return std::erase_if(all_, [&](const Entry& e) { return e.owner == owner; });
    }

    // The game's UI frame: the world's generation and screen now. A world that is not the share's ends it; a panel's screen
    // that changed ends the panel.
    void frame(const Screen& screen, uint32_t gen, std::vector<Ended>* out) {
        end_if(out, [&](const Entry& e) -> uint32_t {
            if (!screen.world || e.gen != gen) return kEndWorld;
            if ((e.what & kPanels) && e.screen != screen.id) return kEndScreen;
            return kEndNone;
        });
    }

    void focus_lost(std::vector<Ended>* out) { end_all(kEndFocus, out); }
    void died(std::vector<Ended>* out) { end_all(kEndDeath, out); }
    // Escape was pressed: the newest MOUSE share ends. False: there is none (Escape is not Kiln's).
    bool escape(std::vector<Ended>* out) { return end_newest(kMouse, kEndEscape, out); }
    // Menu was held: the newest PAD share ends.
    bool menu_held(std::vector<Ended>* out) { return end_newest(kPad, kEndMenuHeld, out); }

    // What to apply with the game on `screen`. Filters only in play; panels wherever they are (they end with their screen).
    Effective effective(const Screen& screen) const {
        Effective r;
        uint32_t decided = 0;
        for (auto it = all_.rbegin(); it != all_.rend(); ++it) {
            const Entry& e = *it;
            const uint32_t mine = e.what & ~decided;
            decided |= e.what;
            if (mine & kPad) r.whole_pad = true;
            if (mine & kMouse) r.mouse = true;
            if (!screen.play) continue;
            if (mine & kLeftStick) r.pad |= kLeftStick, r.v.left_x = e.v.left_x, r.v.left_y = e.v.left_y;
            if (mine & kRightStick) r.pad |= kRightStick, r.v.right_x = e.v.right_x, r.v.right_y = e.v.right_y;
            if (mine & kLeftTrigger) r.pad |= kLeftTrigger, r.v.left_trigger = e.v.left_trigger;
            if (mine & kRightTrigger) r.pad |= kRightTrigger, r.v.right_trigger = e.v.right_trigger;
            if (mine & kMouseLook) r.look = true, r.v.mouse_look = e.v.mouse_look;
            if (mine & kMovement) r.move = true, r.v.move_x = e.v.move_x, r.v.move_y = e.v.move_y;
        }
        if (r.whole_pad) r.pad = 0;
        return r;
    }

    // The channels `handle` decides now (what the game gets of them is its), 0 for one that is not there. With the game not
    // in play a filter decides nothing.
    uint32_t deciding(uint64_t handle, const Screen& screen) const {
        uint32_t decided = 0;  // the whole pad is above the stick and trigger filters, older or newer
        for (const auto& e : all_)
            if (e.what & kPad) decided = kPadChannels;
        for (auto it = all_.rbegin(); it != all_.rend(); ++it) {
            uint32_t mine = it->what & ~decided;
            decided |= it->what;
            if (it->handle != handle) continue;
            if (!screen.play) mine &= kPanels;
            return mine;
        }
        return 0;
    }

    const std::vector<Entry>& all() const { return all_; }  // oldest first
    bool empty() const { return all_.empty(); }
    const Entry* find(uint64_t handle) const {
        for (const auto& e : all_)
            if (e.handle == handle) return &e;
        return nullptr;
    }
    void clear() { all_.clear(); }

private:
    // The reason text cut to kWhyBytes - 1, never inside a UTF-8 sequence.
    static size_t clip(const char* s, size_t n) {
        if (n <= kWhyBytes - 1) return n;
        size_t end = kWhyBytes - 1;
        while (end && (static_cast<unsigned char>(s[end]) & 0xC0) == 0x80) --end;
        return end;
    }
    template <class Why>
    void end_if(std::vector<Ended>* out, Why&& why) {
        for (auto it = all_.begin(); it != all_.end();) {
            const uint32_t reason = why(*it);
            if (!reason) {
                ++it;
                continue;
            }
            if (out) out->push_back({it->handle, it->owner, reason, it->fn, it->user});
            it = all_.erase(it);
        }
    }
    void end_all(uint32_t reason, std::vector<Ended>* out) {
        end_if(out, [&](const Entry&) { return reason; });
    }
    bool end_newest(uint32_t channel, uint32_t reason, std::vector<Ended>* out) {
        for (size_t i = all_.size(); i-- > 0;) {
            const Entry& e = all_[i];
            if (!(e.what & channel)) continue;
            if (out) out->push_back({e.handle, e.owner, reason, e.fn, e.user});
            all_.erase(all_.begin() + static_cast<ptrdiff_t>(i));
            return true;
        }
        return false;
    }

    std::vector<Entry> all_;
};

// ---- applying it ----
inline int16_t stick_value(float v) { return static_cast<int16_t>(std::lround(std::clamp(v, -1.0f, 1.0f) * 32767.0f)); }
inline uint8_t trigger_value(float v) { return static_cast<uint8_t>(std::lround(std::clamp(v, 0.0f, 1.0f) * 255.0f)); }

// An XInput-shaped pad with the effective filters in place. `T`: anything with lx, ly, rx, ry (int16) and lt, rt (uint8).
template <class T>
void apply(const Effective& e, T* pad) {
    if (e.pad & kLeftStick) pad->lx = stick_value(e.v.left_x), pad->ly = stick_value(e.v.left_y);
    if (e.pad & kRightStick) pad->rx = stick_value(e.v.right_x), pad->ry = stick_value(e.v.right_y);
    if (e.pad & kLeftTrigger) pad->lt = trigger_value(e.v.left_trigger);
    if (e.pad & kRightTrigger) pad->rt = trigger_value(e.v.right_trigger);
}

// Mouse deltas scaled, the fraction carried to the next record so that slow movement is not lost. Window thread.
struct LookScale {
    float carry_x = 0, carry_y = 0;
    static int32_t one(int32_t d, float scale, float* carry) {
        if (scale <= 0) {
            *carry = 0;
            return 0;
        }
        const float exact = static_cast<float>(d) * scale + *carry;
        const float whole = std::trunc(exact);
        *carry = exact - whole;
        return static_cast<int32_t>(whole);
    }
    void apply(float scale, int32_t* x, int32_t* y) {
        *x = one(*x, scale, &carry_x);
        *y = one(*y, scale, &carry_y);
    }
};

// Menu held: true once, when it has been down for kMenuHoldMs.
struct HeldFor {
    uint64_t since = 0;
    bool was_down = false, fired = false;
    bool update(bool down, uint64_t now_ms) {
        if (!down) {
            was_down = fired = false;
            return false;
        }
        if (!was_down) {
            was_down = true;
            since = now_ms;
        }
        if (fired || now_ms - since < kMenuHoldMs) return false;
        fired = true;
        return true;
    }
};

}  // namespace kui::share
