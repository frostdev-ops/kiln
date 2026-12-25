// SPDX-License-Identifier: MIT
// cast_core.h on the host: one cast per player, every way a cast ends, what a watcher's last word at the landing does,
// and the game's own casts.
#include <cstdio>
#include <cstring>
#include <vector>

#include "../cast_core.h"

using namespace kw::cast;

static int fails = 0;
#define CHECK(c)                                                 \
    do {                                                         \
        if (!(c)) {                                              \
            std::fprintf(stderr, "FAIL line %d: %s\n", __LINE__, #c); \
            ++fails;                                             \
        }                                                        \
    } while (0)

namespace {

KilnTravelCastRequest to(uint32_t player, double x, uint32_t flags = 0) {
    return KilnTravelCastRequest{sizeof(KilnTravelCastRequest), flags, player, 0, KilnVec3{x, 100, 200}, 0, 0};
}

Seen standing(uint8_t count = 1) {
    Seen s;
    s.exists = true;
    s.has_position = true;
    s.position = {10, 100, 20};
    s.count = count;
    s.health = 100;
    return s;
}

std::vector<uint32_t> states(Book& b) {
    std::vector<uint32_t> out;
    for (const KilnTravelCast& r : b.take_reports()) out.push_back(r.state);
    return out;
}
std::vector<uint32_t> ends(Book& b) {
    std::vector<uint32_t> out;
    for (const KilnTravelCast& r : b.take_reports()) out.push_back(r.end);
    return out;
}

// asked, taken, the Teleport seen, the watcher's last word, arrived
void the_whole_way() {
    Book b;
    uint64_t id = 0;
    CHECK(b.ask(7, to(3, 500), 0, &id) == KILN_OK && id != 0);
    CHECK(b.has_waiting() && b.waiting(3) && !b.waiting(4));
    CHECK(states(b).empty());  // nothing happened yet
    b.passed(id, true, 0, 10);
    CHECK(states(b) == std::vector<uint32_t>{KILN_CAST_CASTING});
    CHECK(!b.has_waiting());
    CHECK(!b.observe(id, standing(), 1000));
    Seen s = standing();
    s.teleport = true;
    CHECK(b.observe(id, s, 4000));
    const KilnVec3 game{11, 100, 21};
    b.announce_landing(id, &game);
    auto r = b.take_reports();
    CHECK(r.size() == 1 && r[0].state == KILN_CAST_LANDING && r[0].target.x == 500);  // ours, not the game's
    CHECK(b.set_target(id, KilnVec3{600, 100, 200}) == KILN_OK);
    const Landing l = b.landing(id);
    CHECK(l.move && l.own && !l.cancel && !l.find_ground && !l.face && l.target.x == 600);
    CHECK(!b.observe(id, s, 4040));                    // still there, not moved yet
    CHECK(!b.observe(id, standing(2), 4080));          // the count went up
    r = b.take_reports();
    CHECK(r.size() == 1 && r[0].state == KILN_CAST_ARRIVED && r[0].end == KILN_CAST_END_NONE);
    CHECK(b.empty() && !b.running(3));
    KilnTravelCast read{};
    CHECK(b.read(id, &read) && read.state == KILN_CAST_ARRIVED && read.target.x == 600);
    CHECK(b.set_target(id, KilnVec3{}) == KILN_ERR_NOT_FOUND && b.cancel(id) == KILN_ERR_NOT_FOUND);
}

void one_cast_per_player() {
    Book b;
    uint64_t first = 0, second = 0, other = 0;
    CHECK(b.ask(7, to(3, 500), 0, &first) == KILN_OK);
    // the same step, another owner: told, and nothing changed
    CHECK(b.ask(8, to(3, 900), 0, &second) == KILN_ERR_UNAVAILABLE && second == first);
    CHECK(b.ask(8, to(4, 900), 0, &other) == KILN_OK && other != first);
    CHECK(b.waiting(3)->rec.target.x == 500 && b.waiting(3)->owner == 7);
    // replace while waiting: the first is canceled, the second waits
    CHECK(b.ask(8, to(3, 900, KILN_CAST_REPLACE), 0, &second) == KILN_OK && second != first);
    auto r = b.take_reports();
    CHECK(r.size() == 1 && r[0].id == first && r[0].state == KILN_CAST_CANCELED && r[0].end == KILN_CAST_END_BY_MOD);
    CHECK(b.waiting(3)->rec.target.x == 900);
    // replace while the character casts: the new one takes the running action over
    b.passed(second, true, 0, 10);
    b.take_reports();
    uint64_t third = 0;
    CHECK(b.ask(7, to(3, 1200, KILN_CAST_REPLACE), 20, &third) == KILN_OK);
    r = b.take_reports();
    CHECK(r.size() == 2 && r[0].id == second && r[0].end == KILN_CAST_END_BY_MOD && r[1].id == third &&
          r[1].state == KILN_CAST_CASTING);
    CHECK(!b.has_waiting() || b.waiting(4));
    // replace during the landing: the landing is the new cast's
    Seen s = standing();
    s.teleport = true;
    CHECK(b.observe(third, s, 4000));
    uint64_t fourth = 0;
    CHECK(b.ask(8, to(3, 1300, KILN_CAST_REPLACE), 4000, &fourth) == KILN_OK);
    CHECK(b.landing(third).move == false);
    CHECK(b.running(3)->rec.id == fourth && b.landing(fourth).move && b.landing(fourth).target.x == 1300);
}

void refused_and_never_taken() {
    Book b;
    uint64_t id = 0;
    b.ask(7, to(3, 500), 0, &id);
    b.passed(id, false, KILN_TRAVEL_REFUSED_SHROUD, 10);
    auto r = b.take_reports();
    CHECK(r.size() == 1 && r[0].state == KILN_CAST_CANCELED && r[0].end == KILN_CAST_END_REFUSED &&
          r[0].refusal == KILN_TRAVEL_REFUSED_SHROUD);
    CHECK(b.empty());
    // the player system never got to it: not for ever
    b.ask(7, to(3, 500), 100, &id);
    CHECK(!b.observe(id, standing(), 100 + kAskedLimitMs));
    CHECK(b.running(3));
    b.observe(id, standing(), 101 + kAskedLimitMs);
    CHECK(ends(b) == std::vector<uint32_t>{KILN_CAST_END_REFUSED});
    CHECK(b.empty());
}

// The game's check let it through and the game still did not start it: in a glide or a long fall it never does without the
// player's switch. Said before anybody reads the end.
void a_refusal_says_why() {
    Book b;
    uint64_t id = 0, other = 0;
    b.ask(7, to(3, 500), 0, &id);
    b.passed(id, false, 0, 10);
    b.ask(7, to(4, 500), 0, &other);
    b.passed(other, false, KILN_TRAVEL_REFUSED_WATER, 10);
    const auto open = b.unexplained();
    CHECK(open.size() == 1 && open[0].id == id && open[0].player == 3);
    b.explain(id, KILN_TRAVEL_REFUSED_GLIDING);
    KilnTravelCast r{};
    CHECK(b.read(id, &r) && r.end == KILN_CAST_END_REFUSED && r.refusal == KILN_TRAVEL_REFUSED_GLIDING);
    CHECK(b.read(other, &r) && r.refusal == KILN_TRAVEL_REFUSED_WATER);
    const auto told = b.take_reports();
    CHECK(told.size() == 2 && told[0].refusal == KILN_TRAVEL_REFUSED_GLIDING && told[1].refusal == KILN_TRAVEL_REFUSED_WATER);
    CHECK(b.unexplained().empty());
}

uint32_t broken_off(Seen later) {
    Book b;
    uint64_t id = 0;
    b.ask(7, to(3, 500), 0, &id);
    b.passed(id, true, 0, 0);
    b.observe(id, standing(), 1);  // the first look: where they stood
    b.observe(id, later, 1000);
    b.observe(id, standing(), 2000);  // back where they stood: what was seen stays seen
    b.observe(id, standing(), 1 + kCastLimitMs);
    auto r = b.take_reports();
    CHECK(b.empty());
    return r.empty() ? 0 : r.back().end;
}

void every_wait_ends() {
    CHECK(broken_off(standing()) == KILN_CAST_END_INTERRUPTED);
    Seen hurt = standing();
    hurt.health = 60;
    CHECK(broken_off(hurt) == KILN_CAST_END_HIT);
    Seen walked = standing();
    walked.position = {12, 100, 20};
    CHECK(broken_off(walked) == KILN_CAST_END_MOVED);
    Seen dead = standing();
    dead.dead = true;
    CHECK(broken_off(dead) == KILN_CAST_END_DIED);
    Seen gone;
    CHECK(broken_off(gone) == KILN_CAST_END_LEFT);
    Seen mounted = standing();
    mounted.rider = true;
    CHECK(broken_off(mounted) == KILN_CAST_END_MOUNTED);

    // the game never moves them after the Teleport came: still an end
    Book b;
    uint64_t id = 0;
    b.ask(7, to(3, 500), 0, &id);
    b.passed(id, true, 0, 0);
    b.observe(id, standing(), 1);  // the first look: where they stood
    Seen s = standing();
    s.teleport = true;
    CHECK(b.observe(id, s, 4000));
    b.take_reports();
    b.observe(id, s, 4000 + kLandedLimitMs);
    CHECK(b.running(3));
    b.observe(id, s, 4001 + kLandedLimitMs);
    CHECK(ends(b) == std::vector<uint32_t>{KILN_CAST_END_INTERRUPTED});

    // held by the landing wait: the landing does not time out under it
    b.ask(7, to(3, 500), 0, &id);
    b.passed(id, true, 0, 0);
    b.observe(id, standing(), 1);
    CHECK(b.observe(id, s, 4000));
    b.take_reports();
    Seen held = s;
    held.held = true;
    b.observe(id, held, 4000 + 3 * kLandedLimitMs);
    CHECK(b.running(3));
    b.observe(id, s, 4000 + 4 * kLandedLimitMs);  // and counts from where the wait let go
    CHECK(b.running(3));
    b.observe(id, standing(2), 4001 + 4 * kLandedLimitMs);
    CHECK(ends(b) == std::vector<uint32_t>{KILN_CAST_END_NONE});

    // on a creature while the destination loads: the landing is dropped, as in the action before it
    b.ask(7, to(3, 500), 0, &id);
    b.passed(id, true, 0, 0);
    b.observe(id, standing(), 1);
    CHECK(b.observe(id, s, 4000));
    b.take_reports();
    CHECK(b.landing(id).move);
    Seen up = held;
    up.rider = true;
    b.observe(id, up, 6000);
    CHECK(b.landing(id).cancel);
    b.observe(id, standing(), 6016);
    CHECK(ends(b) == std::vector<uint32_t>{KILN_CAST_END_MOUNTED});

    // the wait ran out: they stayed, and the cast says why, once the game dropped its Teleport
    b.ask(7, to(3, 500), 0, &id);
    b.passed(id, true, 0, 0);
    b.observe(id, standing(), 1);
    CHECK(b.observe(id, s, 4000));
    b.take_reports();
    Seen stayed = s;
    stayed.not_loaded = true;
    b.observe(id, stayed, 14000);
    CHECK(b.running(3));
    stayed.teleport = false;
    b.observe(id, stayed, 14016);
    CHECK(ends(b) == std::vector<uint32_t>{KILN_CAST_END_NOT_LOADED});
}

void cancel_takes_effect_at_the_landing() {
    Book b;
    uint64_t id = 0;
    b.ask(7, to(3, 500), 0, &id);
    CHECK(b.cancel(id) == KILN_OK);  // still waiting: over at once
    CHECK(ends(b) == std::vector<uint32_t>{KILN_CAST_END_BY_MOD} && b.empty());

    b.ask(7, to(3, 500), 0, &id);
    b.passed(id, true, 0, 0);
    b.observe(id, standing(), 1);  // the first look: where they stood
    b.take_reports();
    CHECK(b.cancel(id) == KILN_OK);
    CHECK(states(b).empty() && b.running(3));  // the action plays on
    Seen s = standing();
    s.teleport = true;
    CHECK(b.observe(id, s, 4000));
    b.announce_landing(id, nullptr);
    const Landing l = b.landing(id);
    CHECK(l.cancel && !l.move);
    b.take_reports();
    b.observe(id, standing(), 4040);  // the Teleport is marked applied: not there for Seen
    CHECK(ends(b) == std::vector<uint32_t>{KILN_CAST_END_BY_MOD} && b.empty());

    // canceled when it was too late: the truth is that they arrived
    b.ask(7, to(3, 500), 0, &id);
    b.passed(id, true, 0, 0);
    b.observe(id, standing(), 1);  // the first look: where they stood
    CHECK(b.observe(id, s, 4000));
    (void)b.landing(id);
    b.cancel(id);
    b.take_reports();
    b.observe(id, standing(2), 4040);
    CHECK(states(b) == std::vector<uint32_t>{KILN_CAST_ARRIVED});
}

void the_games_own() {
    Book b;
    b.game_started(3, 0, false);  // nobody watches: nothing kept
    CHECK(b.empty());
    b.game_started(3, 0, true);
    auto r = b.take_reports();
    CHECK(r.size() == 1 && r[0].state == KILN_CAST_CASTING && (r[0].flags & KILN_CAST_F_FROM_GAME) &&
          !(r[0].flags & KILN_CAST_F_HAS_TARGET));
    const uint64_t id = r[0].id;
    uint64_t mine = 0;
    CHECK(b.ask(7, to(3, 500), 0, &mine) == KILN_ERR_UNAVAILABLE && mine == id);
    Seen s = standing();
    s.teleport = true;
    s.rider = true;  // the game's own travel of a mounted player stays
    CHECK(b.observe(id, s, 4000));
    const KilnVec3 altar{700, 50, 800};
    b.announce_landing(id, &altar);
    r = b.take_reports();
    CHECK(r.size() == 1 && r[0].state == KILN_CAST_LANDING && r[0].target.x == 700);
    Landing l = b.landing(id);
    CHECK(!l.move && !l.cancel);  // nobody touched it: not written
    b.set_target(id, KilnVec3{1, 2, 3});
    l = b.landing(id);
    CHECK(l.move && !l.own && !l.face && l.target.z == 3);

    // the player travels on their own while a mod's cast runs: the mod's is over, theirs is theirs
    Book c;
    c.ask(7, to(3, 500), 0, &mine);
    c.passed(mine, true, 0, 0);
    c.take_reports();
    c.game_started(3, 1000, true);
    r = c.take_reports();
    CHECK(r.size() == 2 && r[0].id == mine && r[0].end == KILN_CAST_END_INTERRUPTED &&
          (r[1].flags & KILN_CAST_F_FROM_GAME));
    CHECK(!(c.landing(c.running(3)->rec.id).move));
}

// The player system's input and control, as much of them as a cast touches.
struct Pass {
    uint8_t input[0x200]{};
    uint8_t control[0x80]{};
    uint32_t u32(const uint8_t* p, size_t at) const {
        uint32_t v;
        std::memcpy(&v, p + at, sizeof v);
        return v;
    }
    void put(uint8_t* p, size_t at, uint32_t v) { std::memcpy(p + at, &v, sizeof v); }
    Pass() {
        for (size_t i = 0; i < sizeof input; ++i) input[i] = static_cast<uint8_t>(i);
        put(input, kInputCount, 5);
        put(control, kControlCount, 5);
    }
};

// whatever the game does with the request, the input and the consumed count are what they were before it
void nothing_stays_behind() {
    for (const bool consumed : {true, false}) {  // taken, or refused without being consumed
        Pass p;
        const Pass before = p;
        Injection in;
        CHECK(inject(p.input, p.control, 3, 1, in));
        CHECK(p.u32(p.input, kInputTarget) == 3 && p.input[kInputType] == 1 && p.u32(p.input, kInputCount) == 6);
        if (consumed) p.put(p.control, kControlCount, 6);
        restore(in);
        CHECK(std::memcmp(p.input, before.input, sizeof p.input) == 0);
        CHECK(std::memcmp(p.control, before.control, sizeof p.control) == 0);
    }
    // a request of the player's own is pending: nothing is written
    Pass p;
    p.put(p.input, kInputCount, 6);
    const Pass before = p;
    Injection in;
    CHECK(!inject(p.input, p.control, 3, 1, in));
    CHECK(std::memcmp(p.input, before.input, sizeof p.input) == 0 && !in.input);
}

void owners_and_worlds() {
    Book b;
    uint64_t waits = 0, casts = 0, other = 0;
    b.ask(7, to(1, 500), 0, &waits);
    b.ask(7, to(2, 500), 0, &casts);
    b.ask(8, to(3, 500), 0, &other);
    b.passed(casts, true, 0, 0);
    b.take_reports();
    b.drop_owner(7);
    CHECK(!b.running(1) && b.running(2) && b.running(2)->owner == 0 && b.running(3)->owner == 8);
    Seen s = standing();
    s.teleport = true;
    CHECK(b.observe(casts, s, 4000));
    CHECK(b.landing(casts).cancel);
    b.take_reports();
    b.stop_world();
    CHECK(b.empty());
    for (const KilnTravelCast& r : b.take_reports()) CHECK(r.state == KILN_CAST_CANCELED && r.end == KILN_CAST_END_STOPPED);
}

}  // namespace

int main() {
    the_whole_way();
    one_cast_per_player();
    refused_and_never_taken();
    a_refusal_says_why();
    every_wait_ends();
    cancel_takes_effect_at_the_landing();
    the_games_own();
    nothing_stays_behind();
    owners_and_worlds();
    if (fails) {
        std::fprintf(stderr, "%d check(s) failed\n", fails);
        return 1;
    }
    std::puts("cast_test: OK");
    return 0;
}
