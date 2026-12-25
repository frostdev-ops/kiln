// SPDX-License-Identifier: MIT
// updraft_math.h: how the updrafts of one flight are counted, and what the game's test is told.
#include <cstdio>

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

    std::printf("%s\n", failures ? "updraft_math: FAILED" : "updraft_math: all passed");
    return failures != 0;
}
