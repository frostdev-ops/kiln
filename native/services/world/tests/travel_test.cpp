// SPDX-License-Identifier: MIT
// travel_core.h on the host: each grant waives its own refusal and no other, a glide is not a fall, the local grants of a
// hosting game never reach a guest, owners' grants count together and end with their owner, and nobody on a creature has
// any.
#include <cstdio>
#include <cstdlib>

#include "../rider_pairs.h"
#include "../travel_core.h"

using namespace kw::travel;

static int fails = 0;
#define CHECK(c)                                                 \
    do {                                                         \
        if (!(c)) {                                              \
            std::fprintf(stderr, "FAIL line %d: %s\n", __LINE__, #c); \
            ++fails;                                             \
        }                                                        \
    } while (0)

namespace {

const StateBits kBits{1ull << 32, 1ull << 37, 1ull << 44, 1ull << 7, 1ull << 14};
const uint64_t kStanding = 1;  // Grounded
const uint64_t kFalls = kBits.falling, kGlides = kBits.gliding, kGlidesFalling = kBits.gliding | kBits.falling;
const uint8_t kAll = kAnswerShroud | kAnswerFalling | kAnswerWater;

void flags_one_by_one() {
    // nobody granted anything: the game's answer stays
    CHECK(waived(0, kFalls, kBits) == 0);
    CHECK(waived(0, kGlidesFalling, kBits) == 0);

    // the Shroud
    CHECK(waived(KILN_TRAVEL_FROM_SHROUD, kStanding, kBits) == kAnswerShroud);
    CHECK(waived(KILN_TRAVEL_FROM_SHROUD, kFalls, kBits) == kAnswerShroud);
    // under water
    CHECK(waived(KILN_TRAVEL_UNDER_WATER, kBits.water, kBits) == kAnswerWater);
    CHECK(waived(KILN_TRAVEL_UNDER_WATER, kStanding, kBits) == kAnswerWater);
    // falling: not for a glide
    CHECK(waived(KILN_TRAVEL_WHILE_FALLING, kFalls, kBits) == kAnswerFalling);
    CHECK(waived(KILN_TRAVEL_WHILE_FALLING, kGlidesFalling, kBits) == 0);
    // gliding: not for a fall
    CHECK(waived(KILN_TRAVEL_WHILE_GLIDING, kGlidesFalling, kBits) == kAnswerFalling);
    CHECK(waived(KILN_TRAVEL_WHILE_GLIDING, kFalls, kBits) == 0);
}

void a_start_during_another_action() {
    CHECK(!may_start(0, kFalls, kBits));
    CHECK(!may_start(0, kGlides, kBits));
    CHECK(may_start(KILN_TRAVEL_WHILE_FALLING, kFalls, kBits));
    CHECK(!may_start(KILN_TRAVEL_WHILE_FALLING, kGlidesFalling, kBits));
    CHECK(may_start(KILN_TRAVEL_WHILE_GLIDING, kGlides, kBits));
    CHECK(!may_start(KILN_TRAVEL_WHILE_GLIDING, kFalls, kBits));
    // standing in another action (a swing, an emote): no grant of this lane passes it
    CHECK(!may_start(KILN_TRAVEL_ALL_GRANTS, kStanding, kBits));
    // a build whose types don't name the states: nothing is passed
    CHECK(!may_start(KILN_TRAVEL_ALL_GRANTS, kFalls, StateBits{}));
}

void the_read() {
    const uint32_t game = refusals(kAll, kGlidesFalling, kBits);
    CHECK(game == (KILN_TRAVEL_REFUSED_SHROUD | KILN_TRAVEL_REFUSED_FALLING | KILN_TRAVEL_REFUSED_WATER |
                   KILN_TRAVEL_REFUSED_GLIDING));
    CHECK(with_grants(game, 0, kGlidesFalling, kBits) == game);
    CHECK(with_grants(game, KILN_TRAVEL_FROM_SHROUD | KILN_TRAVEL_UNDER_WATER, kGlidesFalling, kBits) ==
          (KILN_TRAVEL_REFUSED_FALLING | KILN_TRAVEL_REFUSED_GLIDING));
    CHECK(with_grants(game, KILN_TRAVEL_WHILE_GLIDING, kGlidesFalling, kBits) ==
          (KILN_TRAVEL_REFUSED_SHROUD | KILN_TRAVEL_REFUSED_WATER));
    // the fall grant does not open a glide
    CHECK(with_grants(game, KILN_TRAVEL_WHILE_FALLING, kGlidesFalling, kBits) == game);
    // death stays
    CHECK(with_grants(refusals(0, kBits.dead, kBits), KILN_TRAVEL_ALL_GRANTS, kBits.dead, kBits) ==
          KILN_TRAVEL_REFUSED_DEAD);
}

void a_guest_never_gets_the_hosts_grants() {
    LastAnswer last;
    // the host's map and its own player system see the host's grants
    CHECK(answer_for_local(kAll, KILN_TRAVEL_FROM_SHROUD, kStanding, kBits, last) == (kAnswerFalling | kAnswerWater));
    // the server's player system was asking about a guest without grants: the game's answer is back
    CHECK(answer_for_player(kAnswerFalling | kAnswerWater, 0, kBits, last) == kAll);
    // and about a guest with another grant
    CHECK(answer_for_local(kAll, KILN_TRAVEL_FROM_SHROUD, kStanding, kBits, last) == (kAnswerFalling | kAnswerWater));
    CHECK(answer_for_player(kAnswerFalling | kAnswerWater, KILN_TRAVEL_UNDER_WATER, kBits, last) ==
          (kAnswerShroud | kAnswerFalling));
    // used up: a second look changes nothing
    CHECK(answer_for_player(kAll, KILN_TRAVEL_ALL_GRANTS, kBits, last) == kAll);
    // another mod's after-hook added a refusal between the two places: it stays
    CHECK(answer_for_local(0, 0, kStanding, kBits, last) == 0);
    CHECK(answer_for_player(kAnswerShroud, 0, kBits, last) == kAnswerShroud);
}

void owners() {
    Grants g;
    CHECK(!g.any() && g.of(1) == 0 && g.local() == 0);
    CHECK(!g.set(10, 0, KILN_TRAVEL_FROM_SHROUD));  // nobody
    CHECK(g.set(10, 1, KILN_TRAVEL_FROM_SHROUD));
    CHECK(g.set(11, 1, KILN_TRAVEL_UNDER_WATER));
    CHECK(g.set(11, 2, KILN_TRAVEL_WHILE_FALLING));
    CHECK(g.of(1) == (KILN_TRAVEL_FROM_SHROUD | KILN_TRAVEL_UNDER_WATER) && g.of(2) == KILN_TRAVEL_WHILE_FALLING &&
          g.of(3) == 0 && g.any());
    // one owner changes and takes back only its own
    CHECK(g.set(10, 1, KILN_TRAVEL_WHILE_GLIDING));
    CHECK(g.of(1) == (KILN_TRAVEL_WHILE_GLIDING | KILN_TRAVEL_UNDER_WATER));
    CHECK(g.set(10, 1, 0));
    CHECK(g.of(1) == KILN_TRAVEL_UNDER_WATER);
    CHECK(g.set(10, 7, 0));  // taking back what was never given is fine
    // the landing wait's grant is not one of the travel check's: asked for by mask
    constexpr uint32_t kCheckGrants = KILN_TRAVEL_ALL_GRANTS & ~static_cast<uint32_t>(KILN_TRAVEL_WAIT_FOR_GROUND);
    Grants w;
    CHECK(w.set(10, 3, KILN_TRAVEL_WAIT_FOR_GROUND));
    CHECK(w.any() && w.any(KILN_TRAVEL_WAIT_FOR_GROUND) && !w.any(kCheckGrants));
    CHECK(w.of(3) == KILN_TRAVEL_WAIT_FOR_GROUND);
    w.drop_owner(10);
    CHECK(!w.any(KILN_TRAVEL_WAIT_FOR_GROUND));
    // an owner that unloads takes its grants with it
    g.set_local(11, KILN_TRAVEL_FROM_SHROUD);
    g.set_local(12, KILN_TRAVEL_UNDER_WATER);
    CHECK(g.local() == (KILN_TRAVEL_FROM_SHROUD | KILN_TRAVEL_UNDER_WATER));
    g.drop_owner(11);
    CHECK(g.of(1) == 0 && g.of(2) == 0 && g.local() == KILN_TRAVEL_UNDER_WATER);
    // the server world stops: player ids mean nothing in the next one, the local grants stay
    CHECK(g.set(12, 4, KILN_TRAVEL_FROM_SHROUD));
    g.drop_world();
    CHECK(g.of(4) == 0 && g.local() == KILN_TRAVEL_UNDER_WATER && g.any());
    g.set_local(12, 0);
    CHECK(!g.any());
    // room for MaxPlayers players, not for one more; a player already in can always change
    for (uint32_t i = 1; i <= Grants::MaxPlayers; ++i) CHECK(g.set(20, i, KILN_TRAVEL_FROM_SHROUD));
    CHECK(!g.set(20, 1000, KILN_TRAVEL_FROM_SHROUD));
    CHECK(g.set(21, 1, KILN_TRAVEL_UNDER_WATER));
    CHECK(g.of(1) == (KILN_TRAVEL_FROM_SHROUD | KILN_TRAVEL_UNDER_WATER));
}

// The four switches are for a player on foot. The seat table is the one the hooks and check() ask.
void nobody_on_a_creature() {
    using kw::pairs::is_rider;
    Grants g;
    for (const uint32_t player : {16u, 17u, 18u}) CHECK(g.set(1, player, KILN_TRAVEL_ALL_GRANTS));
    const auto has = [&](uint32_t player) { return on_foot(g, player, is_rider(player)); };
    CHECK(!is_rider(16) && has(16) == KILN_TRAVEL_ALL_GRANTS);

    const kw::pairs::Pair seats[] = {{17, 100}, {16, 200}};  // 16 and 17 each on a creature, 18 beside them
    kw::pairs::publish(seats);
    CHECK(is_rider(16) && is_rider(17) && !is_rider(18));
    CHECK(!is_rider(100) && !is_rider(200) && !is_rider(0));  // whom one sits on is no rider
    CHECK(has(16) == 0 && has(17) == 0 && has(18) == KILN_TRAVEL_ALL_GRANTS);
    // none of the grants reaches the game's answer: in the air on a creature it stays the game's
    LastAnswer last;
    const uint8_t seen = answer_for_local(kAnswerFalling, 0, kFalls, kBits, last);
    CHECK(answer_for_player(seen, has(17), kBits, last) == kAnswerFalling);
    CHECK(!may_start(has(17), kFalls, kBits) && may_start(has(18), kFalls, kBits));

    const kw::pairs::Pair left[] = {{16, 200}};  // 17 got off
    kw::pairs::publish(left);
    CHECK(has(16) == 0 && has(17) == KILN_TRAVEL_ALL_GRANTS);
    kw::pairs::publish({});
    CHECK(!is_rider(16) && has(16) == KILN_TRAVEL_ALL_GRANTS);
    CHECK(on_foot(g, 0, false) == 0);
}

// What a travel that passed the game's check and still did not start is refused for.
void a_busy_character() {
    CHECK(busy_refusal(kStanding, kBits) == 0);
    CHECK(busy_refusal(kFalls, kBits) == KILN_TRAVEL_REFUSED_FALLING);
    CHECK(busy_refusal(kGlidesFalling, kBits) == KILN_TRAVEL_REFUSED_GLIDING);
    CHECK(busy_refusal(kFalls, StateBits{}) == 0);
}

}  // namespace

int main() {
    nobody_on_a_creature();
    a_busy_character();
    flags_one_by_one();
    a_start_during_another_action();
    the_read();
    a_guest_never_gets_the_hosts_grants();
    owners();
    if (fails) {
        std::fprintf(stderr, "travel_test: %d failure(s)\n", fails);
        return 1;
    }
    std::puts("travel_test: OK");
    return 0;
}
