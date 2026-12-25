// SPDX-License-Identifier: MIT
// Execute the production landing-roll hooks (roll.cpp) on fake frames of the game's two places, with the real rule
// snapshots (rules.cpp's store and counters). First of all: no rule, no hook.
#define KILN_RULES_HOST_TEST
#include "rules.cpp"
#include "roll.cpp"

#include <string>

namespace {
int failures = 0;
bool throw_lookup = false;
void check(bool ok, const char* why) { std::printf("%s %s\n", ok ? "PASS" : "FAIL", why); failures += !ok; }
uint32_t local = 0;
bool feature_on = true;

bool KILN_CALL feature(KilnStr n) { return feature_on && std::string(n.ptr, n.len) == "rules.landing_roll"; }
KilnResult KILN_CALL symbol(KilnStr n, uintptr_t* out) {
    const std::string s(n.ptr, n.len);
    if (s == "rules/LandingRoll") *out = 0x5000;
    else if (s == "rules/LandingRollOther") *out = 0x6000;
    else return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}
void set_rule(uint32_t e, const KilnRulesPlayer* rule) { store(g_players[e], rule); }
KilnRulesPlayer no_roll() {
    auto r = kDefault;
    r.flags = KILN_RULES_NO_LANDING_ROLL;
    return r;
}

// One glide landing: the game's action step at the place, then its call of abilities/TriggerSequence, which the hook
// may step over. `where` is the branch the landing takes (0 or 1); returns whether the call ran.
struct Landing {
    uint32_t entity = 3;
    uint8_t answer[32];  // the call's 24-byte result and a byte of the frame behind it
    KilnRegisters r{};
    bool rolls(int where) {
        std::memset(answer, 0xab, sizeof answer);
        r = {};
        const uintptr_t site = where ? 0x6000 : 0x5000;
        r.r13 = reinterpret_cast<uintptr_t>(&entity);
        r.rcx = reinterpret_cast<uintptr_t>(answer);
        r.rax = 0x1111;
        r.rip = site;
        kiln_rules_roll::kBody[where](r);
        return r.rip == site;  // untouched: the game goes on to its call
    }
    bool left_empty(int where) const {
        const uintptr_t site = where ? 0x6000 : 0x5000;
        for (int i = 0; i < 24; ++i)
            if (answer[i] != 0) return false;
        return answer[24] == 0xab && r.rax == r.rcx && r.rip == site + 12;
    }
    bool untouched() const {
        for (uint8_t b : answer)
            if (b != 0xab) return false;
        return r.rax == 0x1111;
    }
};
}  // namespace

bool kiln_rules_bridge::program_rules(void* ctx, KilnRulesPlayer* out) {
    if (throw_lookup) throw 1;
    const uint32_t e = *static_cast<uint32_t*>(ctx);
    if (e == 0) return false;
    if (rules_of(e, out)) return true;
    return local_rules(out) && e == local;
}
uint32_t kiln_rules_bridge::program_entity(void* ctx) { return *static_cast<uint32_t*>(ctx); }

int main() {
    namespace roll = kiln_rules_roll;
    KilnApi api{};
    api.size = sizeof api;
    api.feature = &feature;
    api.symbol = &symbol;

    // ---- nobody uses the rule: nothing in the game ----
    std::string off;
    feature_on = false;
    check(roll::install(&api, 0, off) == 0 && off.find("rules.landing_roll") != std::string::npos,
          "without rules.landing_roll nothing is available and status says why");
    feature_on = true;
    off.clear();
    const int installs = kiln::test::installs, revokes = kiln::test::revokes;
    check(roll::install(&api, 0, off) == KILN_RULES_HOOK2_LANDING_ROLL && off.empty() && kiln::test::installs == installs,
          "with it the rule is available and nothing is hooked at boot");
    roll::world_started();
    check(roll::tick() == 0 && !roll::placed() && kiln::test::installs == installs, "no rule set: no hook");
    {
        auto other = kDefault;
        other.flags = KILN_RULES_AIR_JUMPS | KILN_RULES_UPDRAFTS | KILN_RULES_GLIDE_BOOST;
        set_rule(6, &other);
        check(roll::tick() == 0 && !roll::placed() && kiln::test::installs == installs, "other rules hook nothing of the roll's");
        set_rule(6, nullptr);
    }
    const auto rule = no_roll();
    set_rule(3, &rule);
    check(roll::tick() == 1 && roll::placed() && kiln::test::installs == installs + 2, "the first rule with it: two hooks");
    set_rule(3, nullptr);
    check(roll::tick() == 1 && !roll::placed() && kiln::test::revokes == revokes + 2, "the last rule gone: both come out");
    set_rule(3, &rule);
    roll::tick();

    // ---- both branches: the call is stepped over ----
    for (int where = 0; where < 2; ++where) {
        Landing l;
        const uint64_t before = roll::rolls();
        check(!l.rolls(where) && l.left_empty(where) && roll::rolls() == before + 1,
              where ? "the second branch: the call is left out, its answer empty"
                    : "the first branch: the call is left out, its answer empty");
        Landing other;
        other.entity = 4;
        check(other.rolls(where) && other.untouched(), "a player without the rule: the game's own roll, nothing written");
    }
    // ---- the server world and a joined player's game: the same answer ----
    {
        set_rule(3, nullptr);
        local = 9;
        store(g_local, &rule);
        Landing player;
        player.entity = 9;
        check(!player.rolls(0) && player.left_empty(0), "the player's own copy of the rule does the same in their game");
        Landing other;
        other.entity = 10;
        check(other.rolls(0) && other.untouched(), "and only for their own character");
        store(g_local, nullptr);
        local = 0;
        set_rule(3, &rule);
    }
    // ---- faults and a hook that cannot go in ----
    {
        Landing l;
        const uint64_t before = roll::faults();
        throw_lookup = true;
        check(l.rolls(0) && l.untouched() && roll::faults() == before + 1, "a fault in the lookup: the game's own roll, counted");
        throw_lookup = false;
    }
    set_rule(3, nullptr);
    roll::tick();
    off.clear();
    roll::install(&api, 0, off);
    roll::world_started();
    kiln::test::fail_target = 0x6000;
    set_rule(3, &rule);
    const int revoked = kiln::test::revokes;
    check(roll::tick() == -1 && !roll::placed() && kiln::test::revokes == revoked + 1,
          "one place refuses its hook: the other comes out again and the rule stays off");
    check(roll::tick() == 0 && !roll::placed(), "it is not tried again");
    kiln::test::fail_target = 0;
    set_rule(3, nullptr);

    std::printf("%s\n", failures ? "roll_hook: FAILED" : "roll_hook: all passed");
    return failures != 0;
}
