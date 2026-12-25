// SPDX-License-Identifier: MIT
// wait_core.h on the host: nothing without somebody asking, the wait and its two ends, a destination that flickers or
// changes, a traveller that goes away, dies or gets on a creature, the arm that is never used, a full table, and which
// teleports of the game a travel rule holds.
#include <cstdio>

#include "../wait_core.h"

using namespace kw::wait;

static int fails = 0;
#define CHECK(c)                                                 \
    do {                                                         \
        if (!(c)) {                                              \
            std::fprintf(stderr, "FAIL line %d: %s\n", __LINE__, #c); \
            ++fails;                                             \
        }                                                        \
    } while (0)

namespace {

const Spot kThere{1000, 100, 2000};

std::vector<uint32_t> step(Holds& h, double now, bool pending, bool loaded, bool over = false) {
    return h.step(now, [&](uint32_t) { return pending; }, [&](uint32_t, Source) { return over; },
                  [&](const Spot&) { return loaded; });
}
State state_of(const Holds& h, uint32_t e) {
    State s = State::Armed;
    CHECK(h.state(e, &s));
    return s;
}

void nobody_asked() {
    Holds h;
    CHECK(h.at_apply(7, kThere, false, 0) == Verdict::Pass);
    CHECK(!h.any() && h.size() == 0);
    bool asked = false;
    h.step(100, [&](uint32_t) { return asked = true; }, [&](uint32_t, Source) { return asked = true; },
           [&](const Spot&) { return asked = true; });
    CHECK(!asked);  // an empty table reads nothing of the game
    CHECK(!h.arm(0, Source::Kiln, 0, false, 1000, 0));
}

void waits_until_loaded() {
    Holds h;
    CHECK(h.arm(7, Source::Kiln, 0, false, 3000, 0));
    CHECK(h.holding(7) && state_of(h, 7) == State::Armed);
    step(h, 16, false, true);  // nothing pending yet: an arm is not evaluated
    CHECK(state_of(h, 7) == State::Armed);
    CHECK(h.at_apply(7, kThere, false, 20) == Verdict::Skip);
    step(h, 33, true, false);
    CHECK(h.at_apply(7, kThere, false, 40) == Verdict::Skip);
    step(h, 50, true, true);  // one reading is not enough
    CHECK(h.at_apply(7, kThere, false, 60) == Verdict::Skip);
    step(h, 66, true, true);
    CHECK(state_of(h, 7) == State::Released && !h.holding(7));
    CHECK(h.at_apply(7, kThere, false, 80) == Verdict::Pass);
    step(h, 100, false, true);  // the game applied it
    CHECK(!h.any());
}

void a_flicker_starts_over() {
    Holds h;
    CHECK(h.at_apply(7, kThere, true, 0) == Verdict::Skip);  // the player's rules: no arm needed
    step(h, 16, true, true);
    step(h, 33, true, false);
    step(h, 50, true, true);
    CHECK(state_of(h, 7) == State::Waiting);
    step(h, 66, true, true);
    CHECK(state_of(h, 7) == State::Released);
}

void time_runs_out_and_it_stays() {
    Holds h;
    CHECK(h.arm(7, Source::Kiln, 500, false, 3000, 0));
    CHECK(h.at_apply(7, kThere, false, 100) == Verdict::Skip);
    step(h, 599, true, false);
    CHECK(state_of(h, 7) == State::Waiting);
    step(h, 601, true, true);  // too late, even when it is loaded now
    CHECK(state_of(h, 7) == State::Stay && !h.holding(7));
    CHECK(h.at_apply(7, kThere, false, 610) == Verdict::Abandon);
    step(h, 640, false, false);  // the game dropped the component
    CHECK(state_of(h, 7) == State::Stay);  // still readable
    // a new teleport of the same entity is a new one, not the old one's end
    CHECK(h.at_apply(7, kThere, false, 700) == Verdict::Pass);
    CHECK(!h.any());
}

void stay_is_forgotten() {
    Holds h;
    h.arm(7, Source::Kiln, 100, false, 3000, 0);
    h.at_apply(7, kThere, false, 0);
    step(h, 200, true, false);
    step(h, 216, false, false);
    step(h, 216 + kStayReadableMs - 1, false, false);
    CHECK(h.any());
    step(h, 216 + kStayReadableMs + 1, false, false);
    CHECK(!h.any());
}

void time_runs_out_and_it_goes_on() {
    Holds h;
    CHECK(h.arm(7, Source::Cast, 100, true, 3000, 0));
    CHECK(h.at_apply(7, kThere, false, 0) == Verdict::Skip);
    step(h, 101, true, false);
    CHECK(state_of(h, 7) == State::LandAnyway);
    CHECK(h.at_apply(7, kThere, false, 110) == Verdict::Pass);
}

void another_destination_waits_again() {
    Holds h;
    h.arm(7, Source::Kiln, 0, false, 3000, 0);
    h.at_apply(7, kThere, false, 0);
    step(h, 16, true, true);
    CHECK(h.at_apply(7, Spot{1001, 100, 2000}, false, 20) == Verdict::Skip);  // a drift is the same place
    step(h, 33, true, true);
    CHECK(state_of(h, 7) == State::Released);
    CHECK(h.at_apply(7, Spot{3000, 100, 2000}, false, 40) == Verdict::Skip);
    CHECK(state_of(h, 7) == State::Waiting);
    step(h, 50, true, true);
    CHECK(state_of(h, 7) == State::Waiting);
}

void a_traveller_that_goes_away() {
    Holds h;
    h.arm(7, Source::Rule, 0, false, 3000, 0);
    h.at_apply(7, kThere, false, 0);
    step(h, 16, false, false);  // death, leaving, another system took the component
    CHECK(!h.any());
}

void an_arm_that_is_never_used() {
    Holds h;
    h.arm(7, Source::Cast, 0, false, 1000, 0);
    step(h, 999, false, false);
    CHECK(h.any());
    step(h, 1001, false, false);
    CHECK(!h.any());
    h.arm(7, Source::Cast, 0, false, 1000, 0);
    CHECK(h.at_apply(7, kThere, false, 2000) == Verdict::Pass);  // expired before the tick saw it
    CHECK(!h.any());
}

void disarm_and_forget() {
    Holds h;
    h.arm(7, Source::Cast, 0, false, 1000, 0);
    h.disarm(7, Source::Kiln);  // not its arm
    CHECK(h.any());
    h.disarm(7, Source::Cast);
    CHECK(!h.any());
    h.arm(7, Source::Cast, 0, false, 1000, 0);
    h.at_apply(7, kThere, false, 0);
    h.disarm(7, Source::Cast);  // the game has its teleport: it stays held
    CHECK(state_of(h, 7) == State::Waiting);
    CHECK(h.arm(7, Source::Kiln, 0, true, 1000, 10));  // nothing changes under a waiting one
    step(h, 5, true, false);
    step(h, kDefaultWaitMs + 1, true, false);
    CHECK(state_of(h, 7) == State::Stay);
    h.forget(7, Source::Cast);
    CHECK(!h.any());
}

void limits() {
    Holds h;
    h.arm(7, Source::Kiln, 600000, false, 3000, 0);  // ten minutes are ten minutes
    h.at_apply(7, kThere, false, 0);
    step(h, 599999, true, false);
    CHECK(state_of(h, 7) == State::Waiting);
    step(h, 600000, true, false);
    CHECK(state_of(h, 7) == State::Stay);
    Holds full;
    for (uint32_t e = 1; e <= Holds::Max; ++e) CHECK(full.at_apply(e, kThere, true, 0) == Verdict::Skip);
    CHECK(full.at_apply(1000, kThere, true, 0) == Verdict::Pass);  // no room: the game as it is
    CHECK(!full.arm(1001, Source::Kiln, 0, false, 1000, 0));
    full.clear();
    CHECK(!full.any());
}

// A player who dies while the destination loads stays where they fell, and nothing of the wait is left for the respawn.
void death_ends_the_wait() {
    for (const bool land_anyway : {false, true}) {
        Holds h;
        CHECK(h.arm(7, Source::Cast, 0, land_anyway, 3000, 0));
        CHECK(h.at_apply(7, kThere, false, 0) == Verdict::Skip);
        CHECK(step(h, 16, true, false).empty());
        CHECK(step(h, 33, true, true, true) == std::vector<uint32_t>{7});  // the caller drops their teleport now
        bool broken = false;
        State s{};
        CHECK(h.state(7, &s, &broken) && s == State::Stay && broken && !h.holding(7));
        CHECK(step(h, 50, false, false, true).empty());  // told once
        CHECK(h.at_apply(7, Spot{10, 100, 20}, false, 3000) == Verdict::Pass);  // the respawn
        CHECK(!h.any());
    }
    Holds h;  // the time running out is told the same way, and is no broken wait
    CHECK(h.arm(7, Source::Kiln, 100, false, 3000, 0));
    CHECK(h.at_apply(7, kThere, false, 0) == Verdict::Skip);
    CHECK(step(h, 100, true, false) == std::vector<uint32_t>{7});
    bool broken = true;
    CHECK(h.state(7, nullptr, &broken) && !broken);
}

// A rider's teleport is not held; one that waits already is not let go into ground that is not there because its
// traveller got on a creature.
void riders() {
    Holds h;
    CHECK(h.at_apply(7, kThere, true, 0, true) == Verdict::Pass && !h.any());
    CHECK(h.arm(7, Source::Kiln, 0, false, 3000, 0));
    CHECK(h.at_apply(7, kThere, false, 10, true) == Verdict::Pass && !h.any());  // moved as without the option

    CHECK(h.arm(7, Source::Kiln, 0, false, 3000, 0));
    CHECK(h.at_apply(7, kThere, false, 10) == Verdict::Skip);
    CHECK(h.at_apply(7, kThere, false, 20, true) == Verdict::Skip);
    step(h, 30, true, true);
    step(h, 46, true, true);
    CHECK(h.at_apply(7, kThere, false, 50, true) == Verdict::Pass);
    // who asked is told to over(): a travel ends when its traveller mounts, a mod's teleport does not
    Holds two;
    CHECK(two.at_apply(7, kThere, true, 0) == Verdict::Skip);
    CHECK(two.arm(8, Source::Kiln, 0, false, 3000, 0) && two.at_apply(8, kThere, false, 0) == Verdict::Skip);
    const auto stay = two.step(16, [](uint32_t) { return true; }, [](uint32_t, Source s) { return s != Source::Kiln; },
                               [](const Spot&) { return false; });
    CHECK(stay == std::vector<uint32_t>{7} && two.holding(8));
}

// The travel rule holds what a player started. The game's respawn, its return from outside the world and out of rock use
// the same teleport and are never held.
void only_a_travel_they_started() {
    Travellers t;
    const auto alive = [](uint32_t) { return false; };
    CHECK(!t.any() && !t.travels(7, 0));
    t.started(0, 0);
    CHECK(!t.any());
    t.started(7, 1000);
    CHECK(t.travels(7, 5000) && !t.travels(8, 5000));
    t.step(5000, alive);
    CHECK(t.travels(7, 1000 + Travellers::kLastMs));
    CHECK(!t.travels(7, 1001 + Travellers::kLastMs));  // broken off long ago: what comes now is not that travel
    t.step(1001 + Travellers::kLastMs, alive);
    CHECK(!t.any());
    // killed while casting: the respawn that follows is not held
    t.started(7, 20000);
    t.started(8, 20000);
    t.step(20500, [](uint32_t e) { return e == 7; });
    CHECK(!t.travels(7, 21000) && t.travels(8, 21000));
    t.clear();
    CHECK(!t.any());
    for (uint32_t e = 1; e <= Travellers::Max + 1; ++e) t.started(e, 30000);
    CHECK(t.travels(Travellers::Max, 30000) && !t.travels(Travellers::Max + 1, 30000));
}

}  // namespace

int main() {
    death_ends_the_wait();
    riders();
    only_a_travel_they_started();
    nobody_asked();
    waits_until_loaded();
    a_flicker_starts_over();
    time_runs_out_and_it_stays();
    stay_is_forgotten();
    time_runs_out_and_it_goes_on();
    another_destination_waits_again();
    a_traveller_that_goes_away();
    an_arm_that_is_never_used();
    disarm_and_forget();
    limits();
    if (fails) return 1;
    std::puts("wait_test: ok");
    return 0;
}
