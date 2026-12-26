// SPDX-License-Identifier: MIT
// kiln.ui: a wired DualSense's buttons, sticks and triggers for Kiln (issue 401). The game reads a DualSense through
// DirectInput, not through XInput, so the XInput hooks never see it. Kiln sees each of those reads too (dinput_pad.cpp),
// turns it into the XInput state the rest of kiln.ui works with, and hands it to the code behind the XInput hooks
// (input.cpp input_reader_poll): one more source, not a second path. The rules without Windows; tests/dinput_pad_test.cpp
// checks them on the host.
//  - Mapping: as the game reads a DualSense itself (enshrouded.exe 0xFD7F50, pad type 5): X, Y and Z, Rz are the sticks,
//    Rx, Ry the triggers, the first POV the d-pad, and the buttons Square, Cross, Circle, Triangle, L1, R1, (L2, R2),
//    Create, Options, L3, R3, (PS), touchpad click. The game reads L2 and R2 as axes only, and not the PS button.
//  - Seat: what one reader keeps between two reads. A button already down when the pad gets a slot (a new pad, another
//    slot, the window left and entered again) counts for Kiln only once it was let go and pressed again. A button the
//    game was not shown stays hidden from it until it is let go, also without a slot.
#pragma once
#include <cstddef>
#include <cstdint>
#include <cstring>

#include "input_share.h"
#include "pad_keys.h"
#include "pad_slots.h"

namespace kiln::ui::dinput {

/** The start of DirectInput's DIJOYSTATE2 (the part a gamepad fills). */
struct State {
    int32_t x, y, z, rx, ry, rz;
    int32_t slider[2];
    uint32_t pov[4];
    uint8_t buttons[128];
};
// kiln-game-value: not a game value: DIJOYSTATE2 of the Windows SDK (dinput.h).
static_assert(offsetof(State, pov) == 32 && offsetof(State, buttons) == 48 && sizeof(State) == 176, "DIJOYSTATE2's layout");

inline constexpr uint32_t kCentred = 0xFFFFFFFFu;  // a POV at rest
// kiln-game-value: not a game value: the middle of DirectInput's default axis range.
inline constexpr int32_t kAxisMid = 0x7FFF;        // an axis at rest (DirectInput's default range, 0..0xFFFF)
inline constexpr uint32_t kDpad = 0x000Fu;         // XInput's four d-pad bits
inline constexpr uint32_t kTouchClick = 1u << 18;  // past pad_keys.h held()'s bits: the game reads it, XInput has none

/** DirectInput's button for each bit of held() and the touchpad click; L2 and R2 are also axes. */
struct Button {
    uint8_t index;
    uint32_t bit;
};
inline constexpr Button kButtonMap[] = {
    {0, 0x4000}, {1, 0x1000}, {2, 0x2000}, {3, 0x8000},  // Square, Cross, Circle, Triangle: X, A, B, Y
    {4, 0x0100}, {5, 0x0200}, {8, 0x0020}, {9, 0x0010},  // L1, R1, Create, Options: LB, RB, Back, Start
    {10, 0x0040}, {11, 0x0080}, {13, kTouchClick}};      // L3, R3, the touchpad click

inline uint32_t dpad(uint32_t pov) {
    if (pov >= 36000) return 0;
    uint32_t bits = 0;
    if (pov > 27000 || pov < 9000) bits |= 0x0001;    // up
    if (pov > 9000 && pov < 27000) bits |= 0x0002;    // down
    if (pov > 18000) bits |= 0x0004;                  // left
    if (pov > 0 && pov < 18000) bits |= 0x0008;       // right
    return bits;
}

inline uint32_t buttons(const State& s) {
    uint32_t bits = dpad(s.pov[0]);
    for (const Button& b : kButtonMap)
        if (s.buttons[b.index] & 0x80) bits |= b.bit;
    return bits;
}

/** The same pad as XInput would give it: up and right are positive. */
inline PadState to_pad(const State& s) {
    const auto axis = [](int32_t v) { return v < 0 ? 0 : v > 0xFFFF ? 0xFFFF : v; };
    PadState p{};
    p.buttons = static_cast<uint16_t>(buttons(s));
    p.lt = static_cast<uint8_t>(axis(s.rx) >> 8);
    p.rt = static_cast<uint8_t>(axis(s.ry) >> 8);
    p.lx = static_cast<int16_t>(axis(s.x) - 0x8000);  // kiln-game-value: not a game value: int16's lowest
    p.ly = static_cast<int16_t>(0x7FFF - axis(s.y));
    p.rx = static_cast<int16_t>(axis(s.z) - 0x8000);  // kiln-game-value: not a game value: int16's lowest
    p.ry = static_cast<int16_t>(0x7FFF - axis(s.rz));
    return p;
}

/** Everything held: held()'s bits and the touchpad click. */
inline uint32_t held(const State& s) {
    const PadState p = to_pad(s);
    return kui::pad::held(p.buttons, p.lt, p.rt) | (buttons(s) & kTouchClick);
}

/** Takes the `bits` out of what the game reads. One hidden d-pad direction centres it all: of a diagonal the game would
 *  otherwise see the other direction go down, which it did not see before. */
inline void hide(uint32_t bits, State* s) {
    if (bits & dpad(s->pov[0])) s->pov[0] = kCentred;
    for (const Button& b : kButtonMap)
        if (bits & b.bit) s->buttons[b.index] = 0;
    if (bits & kui::pad::kBitLT) s->rx = s->buttons[6] = 0;
    if (bits & kui::pad::kBitRT) s->ry = s->buttons[7] = 0;
}

/** Nothing held, the sticks centred. */
inline void idle(State* s) {
    std::memset(s, 0, sizeof *s);
    s->x = s->y = s->z = s->rz = kAxisMid;
    for (uint32_t& p : s->pov) p = kCentred;
}

/** A mod's share of the sticks and triggers (input_share.h), written as the game reads this pad. L2 and R2 are axes and
 *  buttons here; the button follows the axis. */
inline void filter(const kui::share::Effective& e, State* s) {
    namespace share = kui::share;
    const auto right_up = [](float v) { return share::stick_value(v) + 0x8000; };  // kiln-game-value: not a game value: int16's lowest
    const auto up_down = [](float v) { return 0x7FFF - share::stick_value(v); };   // kiln-game-value: not a game value: int16's highest
    const auto pull = [s](float v, int button, int32_t* axis) {
        const uint8_t t = share::trigger_value(v);
        *axis = t * 257;  // kiln-game-value: not a game value: 0..255 spread over DirectInput's 0..0xFFFF
        s->buttons[button] = t >= kTriggerThreshold ? 0x80 : 0;
    };
    if (e.pad & share::kLeftStick) s->x = right_up(e.v.left_x), s->y = up_down(e.v.left_y);
    if (e.pad & share::kRightStick) s->z = right_up(e.v.right_x), s->rz = up_down(e.v.right_y);
    if (e.pad & share::kLeftTrigger) pull(e.v.left_trigger, 6, &s->rx);
    if (e.pad & share::kRightTrigger) pull(e.v.right_trigger, 7, &s->ry);
}

/** What became of one poll handed to a slot. */
struct Fed {
    bool ours = false;    // false: the slot went to another source meanwhile
    bool idle = false;    // Kiln has the input
    uint32_t hidden = 0;  // held()'s bits the game must not see until they are let go
    uint32_t later = 0;   // the same for this read only: the slot was busy, the next poll decides
};

/** One DirectInput reader's memory between two reads. `Host` reaches the slots (dinput_pad.cpp: input.cpp's):
 *    bool has(slot, turn)       the slot is still this reader's, without a break
 *    uint32_t take(slot)        makes it this reader's when nobody has it: its turn, else 0
 *    void lost(slot, turn)      lets go of all it holds and gives it back, when it is still this reader's
 *    Fed poll(slot, turn, pad, packet)
 *    bool captured()            Kiln has the input
 *    void filter(state)         a mod's share of the sticks and triggers (filter() above)
 *  Used on the game's input thread only. */
class Seat {
public:
    int slot() const { return slot_; }

    /** The game lost the pad. What was hidden or waiting stays so: the button may be down all the time. */
    template <class Host>
    void lost(Host& host) {
        if (slot_ >= 0) host.lost(slot_, turn_);
        slot_ = -1;
    }

    /** One good read, before the game looks at it. `place`: the slot the pad belongs in now, or below 0 for none. */
    template <class Host>
    void read(Host& host, int place, State* s) {
        const uint32_t now = held(*s);
        waiting_ &= now;
        hidden_ &= now;
        if (slot_ >= 0 && (slot_ != place || !host.has(slot_, turn_))) lost(host);
        if (slot_ < 0 && place >= 0 && (turn_ = host.take(place)) != 0) {
            slot_ = place;
            waiting_ = now;
        }
        bool idle_pad = false;
        uint32_t later = 0;
        if (slot_ >= 0) {
            PadState pad = to_pad(*s);
            kui::pad::hide(waiting_, &pad.buttons, &pad.lt, &pad.rt);
            if (std::memcmp(&pad, &last_, sizeof pad) != 0) ++packet_;
            last_ = pad;
            const Fed fed = host.poll(slot_, turn_, pad, packet_);
            hidden_ |= fed.hidden & now;
            later = fed.later;
            idle_pad = fed.idle;
            if (!fed.ours) slot_ = -1;
        } else {
            idle_pad = host.captured();
        }
        if (idle_pad) {
            hidden_ = now;
            idle(s);
        } else {
            hide(hidden_ | later, s);
            host.filter(s);
        }
    }

private:
    int slot_ = -1;
    uint32_t turn_ = 0;
    uint32_t waiting_ = 0;  // down since before the slot was ours: not Kiln's until let go
    uint32_t hidden_ = 0;   // the game did not see it go down: not the game's until let go
    uint32_t packet_ = 0;   // as XInput's: another number when the state changed
    PadState last_{};
};

}  // namespace kiln::ui::dinput
