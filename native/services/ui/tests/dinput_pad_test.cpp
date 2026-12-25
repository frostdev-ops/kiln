// SPDX-License-Identifier: MIT
// dinput_pad.h: a DualSense's DirectInput state as an XInput pad, what the game may still read of it, and the seat rules.
// No Windows, no controller.
#include "../dinput_pad.h"

#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <utility>
#include <vector>

namespace di = kiln::ui::dinput;
using kiln::ui::PadOwner;
using kiln::ui::PadOwners;
using kiln::ui::PadState;

static int failures = 0;
#define CHECK(c) \
    do { \
        if (!(c)) { \
            std::printf("FAIL line %d: %s\n", __LINE__, #c); \
            ++failures; \
        } \
    } while (0)

static di::State rest() {
    di::State s;
    di::idle(&s);
    return s;
}
static di::State with(std::initializer_list<int> down) {
    di::State s = rest();
    for (int b : down) s.buttons[b] = 0x80;
    return s;
}
constexpr int kSquare = 0, kCross = 1, kCircle = 2, kTouchpad = 13;
constexpr uint32_t kA = 0x1000, kB = 0x2000;

// Slots as input.cpp keeps them, with the presses Kiln counted ("+1000@0") and what it let go ("-1000@0").
struct Host {
    PadOwners owners;
    kui::pad::Tracker tracker[4];
    kui::pad::CaptureTail tail[4];
    std::vector<std::string> log;
    bool menu = false;
    uint32_t keep = 0;      // presses a mod keeps for itself
    int stolen = -1;        // XInput takes this slot inside the next poll
    uint32_t busy = 0;      // another thread is busy with the slot at the next poll: hidden for that read only
    uint32_t packet = 0;

    uint32_t step(int slot, uint32_t held) {
        return tracker[slot].step(held, [&](uint32_t vk, bool down, uint32_t) {
            char b[32];
            std::snprintf(b, sizeof b, "%c%x@%d", down ? '+' : '-', 1u << (vk - kui::pad::kVkFirst), slot);
            log.push_back(b);
            return down && (keep & (1u << (vk - kui::pad::kVkFirst)));
        });
    }
    void xinput(int slot) {  // a good XInput poll with nothing held
        if (owners.of(slot).reader()) step(slot, 0), tail[slot] = {}, owners.give_back(slot);
        owners.take(slot, PadOwner::kXinput);
    }
    void unplug_xinput(int slot) { step(slot, 0), owners.give_back(slot); }

    bool has(int slot, uint32_t turn) { return owners.of(slot).who == 0 && owners.of(slot).turn == turn; }
    uint32_t take(int slot) { return owners.of(slot).who == PadOwner::kNobody ? owners.take(slot, 0) : 0; }
    void lost(int slot, uint32_t turn) {
        if (!has(slot, turn)) return;
        step(slot, 0);
        tail[slot] = {};
        owners.give_back(slot);
    }
    di::Fed poll(int slot, uint32_t turn, const PadState& pad, uint32_t number) {
        if (busy) return {true, menu, 0, std::exchange(busy, 0)};
        packet = number;
        const uint32_t held = kui::pad::held(pad.buttons, pad.lt, pad.rt);
        const uint32_t kept = step(slot, held);
        if (stolen >= 0) xinput(stolen), stolen = -1;
        if (!has(slot, turn)) return {false, menu, kept};
        const uint32_t rest = tail[slot].step(menu, held);
        return {true, menu, kept | (menu ? held : rest)};
    }
    bool captured() { return menu; }
    kui::share::Effective shares;  // a mod's share of the sticks and triggers
    void filter(di::State* s) { di::filter(shares, s); }
    std::string took() {
        std::string all;
        for (const auto& l : log) all += (all.empty() ? "" : " ") + l;
        log.clear();
        return all;
    }
};

static uint32_t game(di::Seat& seat, Host& h, int place, di::State s) {  // what the game reads
    seat.read(h, place, &s);
    return di::held(s);
}

static void mapping() {
    const struct { int button; uint16_t bit; } kMap[] = {{0, 0x4000}, {1, 0x1000}, {2, 0x2000}, {3, 0x8000}, {4, 0x0100},
        {5, 0x0200}, {8, 0x0020}, {9, 0x0010}, {10, 0x0040}, {11, 0x0080}, {6, 0}, {7, 0}, {12, 0}, {13, 0}, {14, 0}};
    for (const auto& m : kMap) CHECK(di::to_pad(with({m.button})).buttons == m.bit);
    const uint16_t kDirections[8] = {0x1, 0x9, 0x8, 0xA, 0x2, 0x6, 0x4, 0x5};  // up, then clockwise
    for (int i = 0; i < 8; ++i) {
        di::State s = rest();
        s.pov[0] = i * 4500u;
        CHECK(di::to_pad(s).buttons == kDirections[i]);
    }
    CHECK(kiln::ui::idle(kiln::ui::settle(di::to_pad(rest()))));
    di::State s = rest();
    s.pov[0] = 0xFFFF;  // some drivers' "centred"
    CHECK(di::to_pad(s).buttons == 0);
    s.x = 0xFFFF, s.y = 0, s.z = 0, s.rz = 0xFFFF;  // left stick right and up, right stick left and down
    s.rx = 0xFFFF, s.ry = 0x8000;
    PadState p = di::to_pad(s);
    CHECK(p.lx == 32767 && p.ly == 32767 && p.rx == -32768 && p.ry == -32768);
    CHECK(p.lt == 255 && p.rt == 128);
    s.x = -5, s.y = 0x20000;  // outside the range: the nearest end
    p = di::to_pad(s);
    CHECK(p.lx == -32768 && p.ly == -32768);
    CHECK(di::held(with({kTouchpad})) == di::kTouchClick);
}

static void hiding() {
    di::State s = with({kCross, kCircle, kTouchpad, 6});
    s.rx = 0xFFFF, s.ry = 0xFFFF, s.x = 123;
    di::hide(kB | di::kTouchClick | kui::pad::kBitLT, &s);
    CHECK(di::held(s) == (kA | kui::pad::kBitRT) && s.rx == 0 && s.buttons[6] == 0 && s.ry == 0xFFFF && s.x == 123);
    s = rest();
    s.pov[0] = 4500;  // up and right
    di::hide(0x1, &s);
    CHECK(s.pov[0] == di::kCentred);  // not "right"
    s.pov[0] = 9000;
    di::hide(0x1, &s);
    CHECK(s.pov[0] == 9000);
}

static void seats() {
    const di::State none = rest(), cross = with({kCross}), circle = with({kCircle});
    {  // press and release: Kiln and the game both get it, once
        Host h;
        di::Seat seat;
        game(seat, h, 0, none);
        CHECK(game(seat, h, 0, cross) == kA && game(seat, h, 0, cross) == kA && game(seat, h, 0, none) == 0);
        CHECK(h.took() == "+1000@0 -1000@0" && h.packet == 3);
    }
    {  // B closes the menu: Kiln's, never the game's while it stays down; also not after a loss
        Host h;
        di::Seat seat;
        h.menu = true;
        game(seat, h, 0, none);
        CHECK(game(seat, h, 0, circle) == 0 && h.took() == "+2000@0");
        h.menu = false;
        CHECK(game(seat, h, 0, circle) == 0);
        seat.lost(h);
        CHECK(h.took() == "-2000@0");
        CHECK(game(seat, h, 0, circle) == 0 && game(seat, h, 0, with({kCircle, kCross})) == kA);
        CHECK(h.took() == "+1000@0");
        CHECK(game(seat, h, 0, none) == 0 && game(seat, h, 0, circle) == kB && h.took() == "-1000@0 +2000@0");
    }
    {  // lost with a button down (unplugged, the window left): one release, no second press while it stays down
        Host h;
        di::Seat seat;
        game(seat, h, 0, none);
        game(seat, h, 0, cross);
        seat.lost(h);
        seat.lost(h);
        CHECK(h.took() == "+1000@0 -1000@0");
        CHECK(game(seat, h, 0, cross) == kA && h.took().empty());
        game(seat, h, 0, none);
        game(seat, h, 0, cross);
        CHECK(h.took() == "+1000@0");
    }
    {  // XInput takes the slot; the pad goes on in the next one, with nothing pressed again
        Host h;
        di::Seat seat;
        game(seat, h, 0, none);
        game(seat, h, 0, cross);
        h.xinput(0);
        CHECK(h.took() == "+1000@0 -1000@0");
        CHECK(game(seat, h, 0, cross) == kA && seat.slot() == -1);  // the search has not moved it yet
        CHECK(game(seat, h, 1, cross) == kA && seat.slot() == 1 && h.took().empty());
        CHECK(h.owners.of(0).who == PadOwner::kXinput);
        game(seat, h, 1, none);
        game(seat, h, 1, cross);
        CHECK(h.took() == "+1000@1");
        // XInput leaves slot 0: only once its clean-up ran is it free
        h.unplug_xinput(0);
        game(seat, h, 0, cross);
        CHECK(h.took() == "-1000@1" && seat.slot() == 0);
    }
    {  // XInput came and went between two reads: a new turn, so no second press
        Host h;
        di::Seat seat;
        game(seat, h, 0, none);
        game(seat, h, 0, cross);
        h.xinput(0);
        h.unplug_xinput(0);
        h.took();
        CHECK(game(seat, h, 0, cross) == kA && seat.slot() == 0 && h.took().empty());
    }
    {  // left to Steam, or the search lost it: one release, nothing counted; the game keeps its pad
        Host h;
        di::Seat seat;
        game(seat, h, 0, none);
        game(seat, h, 0, cross);
        CHECK(game(seat, h, -1, cross) == kA && h.took() == "+1000@0 -1000@0");
        CHECK(game(seat, h, -1, circle) == kB && h.took().empty());
        // but with Kiln's menu open it reads an idle pad, and what was held then stays hidden
        h.menu = true;
        di::State s = circle;
        s.x = 0;
        seat.read(h, -1, &s);
        CHECK(di::held(s) == 0 && s.x == di::kAxisMid);
        h.menu = false;
        CHECK(game(seat, h, -1, circle) == 0 && game(seat, h, -1, none) == 0 && game(seat, h, -1, circle) == kB);
    }
    {  // a slot change with a button down, then the menu opens and closes: no press for the game
        Host h;
        di::Seat seat;
        game(seat, h, 0, none);
        game(seat, h, 0, cross);
        game(seat, h, 1, cross);
        h.menu = true;
        CHECK(game(seat, h, 1, with({kCross, kTouchpad})) == 0);
        h.menu = false;
        CHECK(game(seat, h, 1, with({kCross, kTouchpad})) == 0);
        CHECK(game(seat, h, 1, with({kTouchpad})) == 0 && game(seat, h, 1, none) == 0);
        CHECK(game(seat, h, 1, with({kTouchpad})) == di::kTouchClick);
    }
    {  // a mod keeps a button, then the slot changes: still not the game's
        Host h;
        di::Seat seat;
        h.keep = 0x4000;
        game(seat, h, 0, none);
        CHECK(game(seat, h, 0, with({kSquare})) == 0);
        CHECK(game(seat, h, 1, with({kSquare})) == 0 && game(seat, h, 1, none) == 0);
    }
    {  // another source takes the slot inside our own poll (a press handler polled it)
        Host h;
        di::Seat seat;
        game(seat, h, 0, none);
        h.menu = true;
        h.stolen = 0;
        CHECK(game(seat, h, 0, cross) == 0 && seat.slot() == -1);
        CHECK(h.took() == "+1000@0 -1000@0");
        CHECK(game(seat, h, 1, cross) == 0 && h.took().empty());
    }
    {  // the slot is busy at the read that brings A: not the game's yet, then a press for both
        Host h;
        di::Seat seat;
        game(seat, h, 0, none);
        h.busy = 0x1000;
        CHECK(game(seat, h, 0, cross) == 0 && h.took().empty());
        CHECK(game(seat, h, 0, cross) == 0x1000 && h.took() == "+1000@0");
    }
    {  // a trigger is up below XInput's threshold
        Host h;
        di::Seat seat;
        h.menu = true;
        di::State s = rest();
        s.rx = 0xFFFF;
        CHECK(game(seat, h, 0, s) == 0);
        h.menu = false;
        CHECK(game(seat, h, 0, s) == 0);
        s.rx = 29 << 8;
        game(seat, h, 0, s);
        s.rx = 30 << 8;
        CHECK(game(seat, h, 0, s) == kui::pad::kBitLT);
    }
}

// A mod's share of the sticks and triggers (input_share.h) on the DirectInput pad.
static void shares() {
    di::State s = rest();
    s.x = 0x1000, s.y = 0x2000, s.z = 0x3000, s.rz = 0x4000, s.rx = 0xFFFF, s.buttons[6] = 0x80;
    {  // nobody takes anything: the game reads the same bytes
        Host h;
        di::Seat seat;
        di::State read = s;
        seat.read(h, 0, &read);
        CHECK(std::memcmp(&read, &s, sizeof s) == 0);
    }
    {  // replaced channels only; up and right are positive as with XInput; the trigger's button follows its axis
        Host h;
        di::Seat seat;
        h.shares.pad = kui::share::kLeftStick | kui::share::kLeftTrigger | kui::share::kRightTrigger;
        h.shares.v.left_x = 1, h.shares.v.left_y = 1, h.shares.v.right_trigger = 1;
        di::State read = s;
        seat.read(h, 0, &read);
        const PadState p = di::to_pad(read);
        CHECK(p.lx == 32767 && p.ly == 32767);
        CHECK(p.lt == 0 && read.buttons[6] == 0 && p.rt == 255 && read.buttons[7] == 0x80);
        CHECK(read.z == 0x3000 && read.rz == 0x4000);
        h.shares.pad = kui::share::kRightStick;
        h.shares.v.right_x = -1, h.shares.v.right_y = -1;
        read = s;
        seat.read(h, 0, &read);
        CHECK(di::to_pad(read).rx == -32767 && di::to_pad(read).ry == -32767 && read.x == 0x1000);
        h.shares.pad = 0;  // given back: as it is again
        read = s;
        seat.read(h, 0, &read);
        CHECK(std::memcmp(&read, &s, sizeof s) == 0);
    }
    {  // Kiln has the pad (a screen or a whole-pad share): idle, whatever the filters say
        Host h;
        di::Seat seat;
        h.menu = true;
        h.shares.pad = kui::share::kLeftStick;
        h.shares.v.left_x = 1;
        di::State read = s, idle = rest();
        seat.read(h, 0, &read);
        CHECK(std::memcmp(&read, &idle, sizeof idle) == 0);
    }
}

int main() {
    mapping();
    hiding();
    seats();
    shares();
    if (failures) return EXIT_FAILURE;
    std::puts("dinput_pad_test: ok");
    return EXIT_SUCCESS;
}
