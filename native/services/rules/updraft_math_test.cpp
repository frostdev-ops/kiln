// SPDX-License-Identifier: MIT
// updraft_math.h: how the updrafts of one flight are counted, and what the game's test is told.
#include <cstdio>
#include <cstring>

#include "updraft_math.h"

namespace {
int failures = 0;
void check(bool ok, const char* why) { std::printf("%s %s\n", ok ? "PASS" : "FAIL", why); failures += !ok; }
constexpr int64_t kS = 1'000'000'000;
}  // namespace

int main() {
    using namespace kiln_updraft;
    // one flight of a rule of three: the game's flag is clear at the first press and stays set after it
    Flight f;
    auto d = decide(f, false, 10 * kS, 3);
    check(d.allowed && !d.repeat, "the first of a flight is the game's own");
    record(f, 10 * kS);
    d = decide(f, true, 10 * kS + kS / 2, 3);
    check(!d.allowed, "half a second later: too soon");
    d = decide(f, true, 12 * kS, 3);
    check(d.allowed && d.repeat, "the second");
    record(f, 12 * kS);
    d = decide(f, true, 14 * kS, 3);
    check(d.allowed && d.repeat, "the third");
    record(f, 14 * kS);
    d = decide(f, true, 16 * kS, 3);
    check(!d.allowed && f.count == 3, "no fourth");
    d = decide(f, false, 20 * kS, 3);
    check(d.allowed && !d.repeat && f.count == 0, "back on the ground (the flag clear): the count starts over");

    // a prediction replays ticks it has run: the same start counts once, and an earlier tick does not see later ones
    Flight r;
    record(r, 10 * kS);
    record(r, 12 * kS);
    record(r, 10 * kS);
    record(r, 12 * kS);
    check(r.count == 2, "replayed starts count once");
    d = decide(r, true, 12 * kS, 2);
    check(d.allowed, "replaying the second updraft's tick: one before it, so it is taken again");
    d = decide(r, true, 14 * kS, 2);
    check(!d.allowed, "after both, none left");
    record(r, 12 * kS);
    check(r.count == 2, "and the replayed start adds nothing");

    // the edges
    Flight z;
    d = decide(z, false, 5 * kS, 0);
    check(!d.allowed, "a rule of 0: not even the first");
    Flight w;
    d = decide(w, true, 5 * kS, 1);
    check(!d.allowed, "a rule of 1 is the game's one: a spent flag stays spent");
    d = decide(w, true, 5 * kS, 2);
    check(d.allowed && d.repeat, "a flag the game or a mod set counts as one used");
    Flight many;
    for (int i = 1; i <= 100; ++i) record(many, i * 2 * kS);
    d = decide(many, true, 300 * kS, 101);
    check(many.count == 100 && d.allowed, "100 of 101 taken: one left (only the newest times are kept)");
    d = decide(many, true, 300 * kS, 100);
    check(!d.allowed, "of 100: none");
    record(many, 3 * kS);  // older than every kept time (no replay reaches this far back)
    check(many.count == 101 && many.kept == kRecent, "a start older than the kept ones still counts");
    Flight big;
    d = decide(big, true, 5 * kS, UINT32_MAX);
    check(d.allowed, "a very large rule");

    // the pushes on a character: only the updraft's (straight up, kept alive by hang gliding)
    constexpr Lifts at{16, 40, 0, 32};
    constexpr uint64_t hanging = 1ull << 37;
    uint8_t comp[176] = {};
    const auto put = [&](uint32_t i, float x, float y, float z, uint64_t mask) {
        const float v[3] = {x, y, z};
        std::memcpy(comp + 16 + i * 40, v, sizeof v);
        std::memcpy(comp + 16 + i * 40 + 32, &mask, sizeof mask);
        comp[16 + i * 40 + 16] = 1;  // a start time
    };
    put(0, 0, 20, 0, hanging);             // the lift
    put(1, 3, 20, 0, hanging);             // sideways too: something else's
    put(2, 0, 20, 0, hanging | 1u << 3);   // kept alive by more: something else's
    put(3, 0, -5, 0, hanging);             // downward
    uint8_t before[176];
    std::memcpy(before, comp, sizeof comp);
    check(lifts(comp, sizeof comp, at, hanging, false) == 1 && std::memcmp(comp, before, sizeof comp) == 0,
          "one of four is the updraft's, and counting writes nothing");
    check(lifts(comp, sizeof comp, at, hanging, true) == 1, "taken");
    bool emptied = true;
    for (int i = 16; i < 56; ++i) emptied = emptied && comp[i] == 0;
    check(emptied && std::memcmp(comp + 56, before + 56, sizeof comp - 56) == 0, "that one emptied, the others and the rest as before");
    check(lifts(comp, sizeof comp, at, hanging, false) == 0, "none left");
    put(3, 0, 8, 0, hanging);
    check(lifts(comp, 100, at, hanging, true) == 0, "a component shorter than the entry: not read");
    check(lifts(nullptr, 176, at, hanging, true) == 0 && lifts(comp, sizeof comp, Lifts{}, hanging, true) == 0 &&
              lifts(comp, sizeof comp, at, 0, true) == 0,
          "no component, no layout, no bit: nothing");

    std::printf("%s\n", failures ? "updraft_math: FAILED" : "updraft_math: all passed");
    return failures != 0;
}
