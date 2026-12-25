// SPDX-License-Identifier: MIT
// air_math.h against the game's double jump as both builds have it (players/JumpStep): at most one jump behind the
// character, and 0.2 to 0.85 s since the time it measures from.
#include "air_math.h"

#include <cstdio>
#include <initializer_list>

namespace {
int failures = 0;
void check(bool ok, const char* why) { std::printf("%s %s\n", ok ? "PASS" : "FAIL", why); failures += !ok; }
constexpr int64_t kMs = 1'000'000;

bool game_takes(uint8_t count, int64_t from, int64_t now) {
    const int64_t since = now - from;
    return count <= 1 && since >= 200 * kMs && since <= 850 * kMs;
}
}  // namespace

int main() {
    using namespace kiln_air;
    check(used(0) == 0 && used(1) == 0 && used(2) == 1 && used(5) == 4, "used: the ground's jump is not one in the air");

    const int64_t now = 100'000 * kMs;
    // two air jumps after a ground jump long ago: the game is shown one jump and an open window, twice
    uint8_t count = 1;
    int64_t last = now - 3000 * kMs;
    int taken = 0;
    for (int i = 0; i < 4; ++i) {
        const int64_t t = now + i * 1000 * kMs;
        const Offer o = offer(count, last, t, 2);
        if (!game_takes(o.count, o.from, t)) continue;
        count = static_cast<uint8_t>(count_before(count) + 1);
        last = t;
        ++taken;
    }
    check(taken == 2 && count == 3, "AirJumps 2 after a ground jump: two jumps in the air, the next refused");

    // out of a fall (walked off a ledge): the same count of jumps
    count = 0, last = now - 60'000 * kMs, taken = 0;
    for (int i = 0; i < 4; ++i) {
        const int64_t t = now + i * 400 * kMs;
        const Offer o = offer(count, last, t, 2);
        if (!game_takes(o.count, o.from, t)) continue;
        count = static_cast<uint8_t>(count_before(count) + 1);
        last = t;
        ++taken;
    }
    check(taken == 2 && count == 3, "AirJumps 2 out of a fall: two jumps in the air");

    Offer o = offer(1, now - 199 * kMs, now, 3);
    check(!game_takes(o.count, o.from, now), "a press 0.199 s after the last jump is too soon, as the game's own");
    o = offer(1, now - 201 * kMs, now, 3);
    check(game_takes(o.count, o.from, now), "0.201 s after it is taken");
    o = offer(1, now - 30'000 * kMs, now, 1);
    check(o.allowed && game_takes(o.count, o.from, now), "30 s into a fall the jump is still there");
    o = offer(1, now - 1000 * kMs, now, 0);
    check(!o.allowed && !game_takes(o.count, o.from, now), "AirJumps 0: none, whatever the character learned");
    o = offer(0, INT64_MIN, INT64_MIN + 1, 1);
    check(o.from == INT64_MIN, "a clock at its end does not wrap");

    // one press of jump and glider: the jump's exactly while the game would take the jump it is offered
    bool same = true;
    for (uint8_t behind : {0, 1, 2, 3, 250})
        for (uint32_t jumps : {0u, 1u, 2u, 250u})
            for (int64_t ago : {1 * kMs, 199 * kMs, 200 * kMs, 5'000 * kMs}) {
                const Offer shown = offer(behind, now - ago, now, jumps);
                same = same && jump_first(behind, now - ago, now, jumps) == game_takes(shown.count, shown.from, now);
            }
    check(same, "a press of both is the jump's while there is one the game takes, else the glider's");
    check(jump_first(3, now, now, 2), "and the jump's when this step took the last one with it");

    check(count_before(0) == 1 && count_before(1) == 1 && count_before(7) == 7, "a jump out of a fall counts as one in the air");
    check(count_before(250) == 249 && count_before(255) == 249, "the count's byte never wraps");
    check(used(static_cast<uint8_t>(count_before(250) + 1)) < 250, "from 250 jumps on a rule never runs out");

    check(count_for_used(0, 0) == 0 && count_for_used(3, 0) == 1, "writing 0 used gives every jump back");
    check(count_for_used(1, 2) == 3 && used(count_for_used(0, 2)) == 2, "writing n used reads back n");
    check(count_for_used(1, 100'000) == 250, "a count past the byte is held at the ceiling");

    check(speed_after(2.0f, 14.0f, 10.0f) == 10.0f, "falling at 12: the jump leaves going up at the rule's 10");
    check(speed_after(-3.0f, 6.0f, 10.0f) == 10.0f, "still going down after the game's impulse: the rule's speed");
    check(speed_after(12.0f, 14.0f, 10.0f) == 12.0f, "faster than the rule's already: the game's");
    check(speed_after(8.0f, 6.0f, 10.0f) == 8.0f, "a jump while still rising is the game's");
    check(speed_after(2.0f, 14.0f, 0.0f) == 2.0f, "no speed set: the game's");

    std::printf("%s\n", failures ? "air_math: FAILED" : "air_math: all passed");
    return failures != 0;
}
