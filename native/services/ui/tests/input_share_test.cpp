// SPDX-License-Identifier: MIT
// input_share.h: who holds what of the game's input, who wins, and every way a share ends. No Windows, no controller.
#include "../input_share.h"

#include <cstdio>
#include <cstdlib>
#include <string>
#include <vector>

using namespace kui::share;

static int failures = 0;
#define CHECK(c) \
    do { \
        if (!(c)) { \
            std::printf("FAIL line %d: %s\n", __LINE__, #c); \
            ++failures; \
        } \
    } while (0)

struct Pad {
    uint16_t buttons = 0x1000;
    uint8_t lt = 10, rt = 20;
    int16_t lx = 100, ly = 200, rx = 300, ry = 400;
};

static const Screen kPlay{true, true, 0x701}, kMap{true, false, 0x705}, kMenu{false, false, 0x200};

struct Fixture {
    Table t;
    uint64_t next = 0;
    std::vector<Ended> out;

    uint64_t take(uint32_t what, const Values& v = {}, uint64_t owner = 1, const Screen& at = kPlay, uint32_t gen = 1) {
        const uint64_t h = ++next;
        CHECK(t.take(h, owner, what, v, "why", 3, 0, nullptr, at, gen, true, 0) == Take::Ok);
        return h;
    }
    Pad read(const Screen& at = kPlay) {
        Pad p;
        apply(t.effective(at), &p);
        return p;
    }
    // "<handle>:<why> ..." of what ended since the last look
    std::string ended() {
        std::string s;
        for (const auto& e : out) s += (s.empty() ? "" : " ") + std::to_string(e.handle) + ":" + std::to_string(e.why);
        out.clear();
        return s;
    }
};

static bool untouched(const Pad& p) {
    const Pad fresh;
    return p.buttons == fresh.buttons && p.lt == fresh.lt && p.rt == fresh.rt && p.lx == fresh.lx && p.ly == fresh.ly &&
           p.rx == fresh.rx && p.ry == fresh.ry;
}

static void refusals() {
    CHECK(!valid(0, {}) && !valid(256, {}) && valid(kAll, {}));
    Values v;
    v.left_x = 1.01f;
    CHECK(!valid(kLeftStick, v) && valid(kRightStick, v));  // a channel not taken is not looked at
    v.left_x = __builtin_nanf("");
    CHECK(!valid(kLeftStick, v));
    v = {};
    v.left_trigger = -0.1f;
    CHECK(!valid(kLeftTrigger, v));
    v = {};
    v.mouse_look = kMaxMouseLook + 0.1f;
    CHECK(!valid(kMouseLook, v));
    v.mouse_look = -1;
    CHECK(!valid(kMouseLook, v));

    Table t;
    CHECK(t.take(1, 1, 0, {}, nullptr, 0, 0, nullptr, kPlay, 1, true, 0) == Take::Invalid);
    CHECK(t.take(1, 1, kPad, {}, nullptr, 0, 0, nullptr, kMenu, 1, true, 0) == Take::NotInWorld);
    CHECK(t.take(1, 1, kPad, {}, nullptr, 0, 0, nullptr, kPlay, 1, false, 0) == Take::Unfocused);
    for (uint64_t h = 1; h <= kMaxShares; ++h) CHECK(t.take(h, 1, kPad, {}, nullptr, 0, 0, nullptr, kPlay, 1, true, 0) == Take::Ok);
    CHECK(t.take(99, 1, kPad, {}, nullptr, 0, 0, nullptr, kPlay, 1, true, 0) == Take::Full);
}

static void nobody() {
    Fixture f;
    CHECK(!f.t.effective(kPlay).any() && !f.t.effective(kMap).any());
    CHECK(untouched(f.read()));
    f.t.frame(kMenu, 2, &f.out);
    f.t.focus_lost(&f.out);
    f.t.died(&f.out);
    CHECK(!f.t.escape(&f.out) && !f.t.menu_held(&f.out) && f.ended().empty());
}

static void filters() {
    Fixture f;
    Values steer;
    steer.left_x = -1;
    steer.left_y = 0.5f;
    const uint64_t a = f.take(kLeftStick, steer);
    Pad p = f.read();
    CHECK(p.lx == -32767 && p.ly == 16384 && p.rx == 300 && p.ry == 400 && p.lt == 10 && p.rt == 20 && p.buttons == 0x1000);
    CHECK(f.t.set(a, kRightTrigger, {}, kPlay));  // "nothing" instead of the trigger; the stick is the game's again
    p = f.read();
    CHECK(p.lx == 100 && p.rt == 0 && p.lt == 10);
    CHECK(!f.t.set(99, kRightTrigger, {}, kPlay));
    CHECK(f.t.release(a) && !f.t.release(a) && untouched(f.read()));
}

static void two_owners() {
    Fixture f;
    Values one, two;
    one.left_x = 1;
    one.right_x = 1;
    two.left_x = -1;
    const uint64_t a = f.take(kLeftStick | kRightStick, one, 1);
    const uint64_t b = f.take(kLeftStick, two, 2);
    Pad p = f.read();
    CHECK(p.lx == -32767 && p.rx == 32767);  // the newest share that takes a channel decides it
    CHECK(f.t.deciding(a, kPlay) == kRightStick && f.t.deciding(b, kPlay) == kLeftStick && f.t.deciding(99, kPlay) == 0);
    CHECK(f.t.set(a, kLeftStick | kRightStick, one, kPlay));  // new values do not move it up
    CHECK(f.read().lx == -32767);
    CHECK(f.t.release(b) && f.read().lx == 32767);  // the older one decides again
    // the whole pad is above every stick and trigger filter, older or newer
    const uint64_t pad = f.take(kPad, {}, 2);
    const uint64_t c = f.take(kLeftStick, two, 3);
    const Effective e = f.t.effective(kPlay);
    CHECK(e.whole_pad && e.pad == 0);
    CHECK(f.t.deciding(pad, kPlay) == kPad && f.t.deciding(c, kPlay) == 0 && f.t.deciding(a, kPlay) == 0);
    // an owner that goes takes only its own, without a callback
    CHECK(f.t.owner_gone(2) == 1 && f.t.owner_gone(2) == 0);
    CHECK(!f.t.effective(kPlay).whole_pad && f.read().lx == -32767 && f.read().rx == 32767 && f.ended().empty());
    CHECK(f.t.owner_gone(3) == 1 && f.t.owner_gone(1) == 1 && untouched(f.read()));
}

static void ends() {
    Values v;
    v.left_x = 1;
    {  // focus
        Fixture f;
        f.take(kLeftStick, v);
        f.take(kPad);
        f.take(kMouse);
        f.t.focus_lost(&f.out);
        CHECK(f.ended() == "1:1 2:1 3:1" && !f.t.effective(kPlay).any() && untouched(f.read()));
    }
    {  // the world stops, or another one starts
        Fixture f;
        f.take(kLeftStick, v);
        f.t.frame(kPlay, 1, &f.out);
        CHECK(f.ended().empty());
        f.t.frame(kPlay, 2, &f.out);
        CHECK(f.ended() == "1:2" && untouched(f.read()));
        f.take(kMouseLook, {}, 1, kPlay, 2);
        f.t.frame(kMenu, 2, &f.out);
        CHECK(f.ended() == "2:2");
    }
    {  // a game screen: a panel ends, a filter waits
        Fixture f;
        f.take(kLeftStick, v);
        f.take(kMouse);
        f.take(kPad);
        f.t.frame(kMap, 1, &f.out);
        CHECK(f.ended() == "2:3 3:3");
        CHECK(untouched(f.read(kMap)) && !f.t.effective(kMap).any() && f.t.deciding(1, kMap) == 0);
        f.t.frame(kPlay, 1, &f.out);
        CHECK(f.ended().empty() && f.read().lx == 32767);
    }
    {  // a panel added over the map to a share taken in play: the map's, not the screen's the share was taken on
        Fixture f;
        const uint64_t h = f.take(kLeftStick, v);
        f.t.frame(kMap, 1, &f.out);
        CHECK(f.t.set(h, kLeftStick | kMouse, v, kMap));
        f.t.frame(kMap, 1, &f.out);
        CHECK(f.ended().empty() && f.t.effective(kMap).mouse);
        CHECK(f.t.set(h, kMouse, v, kPlay));  // the panel it has stays the map's
        f.t.frame(kPlay, 1, &f.out);
        CHECK(f.ended() == "1:3");
    }
    {  // a panel opened over the map: it stays while the map does, and ends when the map closes
        Fixture f;
        const uint64_t h = f.take(kMouse, {}, 1, kMap);
        CHECK(f.t.effective(kMap).mouse && f.t.deciding(h, kMap) == kMouse);
        f.t.frame(kMap, 1, &f.out);
        CHECK(f.ended().empty());
        f.t.frame(kPlay, 1, &f.out);
        CHECK(f.ended() == "1:3");
    }
    {  // death
        Fixture f;
        f.take(kLeftStick, v);
        f.take(kPad);
        f.t.died(&f.out);
        CHECK(f.ended() == "1:4 2:4" && untouched(f.read()));
    }
    {  // Escape: the newest mouse panel, one at a time
        Fixture f;
        f.take(kMouse, {}, 1);
        f.take(kMouse, {}, 2);
        f.take(kPad);
        CHECK(f.t.escape(&f.out) && f.ended() == "2:5" && f.t.effective(kPlay).mouse);
        CHECK(f.t.escape(&f.out) && f.ended() == "1:5" && !f.t.effective(kPlay).mouse);
        CHECK(!f.t.escape(&f.out) && f.ended().empty() && f.t.effective(kPlay).whole_pad);
    }
    {  // Menu held: the newest pad panel
        Fixture f;
        f.take(kPad);
        f.take(kMouse);
        CHECK(f.t.menu_held(&f.out) && f.ended() == "1:6" && !f.t.effective(kPlay).whole_pad);
        CHECK(!f.t.menu_held(&f.out));
    }
}

static void reason_text() {
    Table t;
    std::string why(70, 'a');
    CHECK(t.take(1, 1, kPad, {}, why.data(), why.size(), 0, nullptr, kPlay, 1, true, 0) == Take::Ok);
    CHECK(t.find(1) && t.find(1)->why == std::string(kWhyBytes - 1, 'a'));
    why = std::string(kWhyBytes - 2, 'a') + "\xC3\xA9";  // a two-byte letter across the cut: left out whole
    CHECK(t.take(2, 1, kPad, {}, why.data(), why.size(), 0, nullptr, kPlay, 1, true, 0) == Take::Ok);
    CHECK(t.find(2)->why == std::string(kWhyBytes - 2, 'a'));
}

static void look_scale() {
    LookScale s;
    int32_t x = 7, y = -3;
    s.apply(0, &x, &y);
    CHECK(x == 0 && y == 0);
    int32_t sx = 0, sy = 0;
    for (int i = 0; i < 4; ++i) {
        x = 1;
        y = -1;
        s.apply(0.5f, &x, &y);
        sx += x;
        sy += y;
    }
    CHECK(sx == 2 && sy == -2);  // the fraction is carried: slow movement is not lost
    x = 3;
    y = -3;
    s.apply(2, &x, &y);
    CHECK(x == 6 && y == -6);
}

static void menu_hold() {
    HeldFor h;
    CHECK(!h.update(true, 0) && !h.update(true, 999) && h.update(true, 1001) && !h.update(true, 5000));
    CHECK(!h.update(false, 5001) && !h.update(true, 6000) && h.update(true, 6000 + kMenuHoldMs));
}

int main() {
    refusals();
    nobody();
    filters();
    two_owners();
    ends();
    reason_text();
    look_scale();
    menu_hold();
    if (failures) return EXIT_FAILURE;
    std::puts("input_share_test: ok");
    return EXIT_SUCCESS;
}
