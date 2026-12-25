// SPDX-License-Identifier: MIT
// Execute the production jump hooks (air.cpp, air_math.h) on fake frames of the game's five places, with the real rule
// snapshots (rules.cpp's store and counters). First of all: no rule, no hook.
#define KILN_RULES_HOST_TEST
#include "rules.cpp"
#include "air.cpp"
#include "fake_gf.h"

#include <string>
#include <vector>

namespace {
int failures = 0, lookups = 0;
bool throw_lookup = false;
void check(bool ok, const char* why) { std::printf("%s %s\n", ok ? "PASS" : "FAIL", why); failures += !ok; }
uint32_t local = 0;
bool feature_on = true;
kiln_rules_test::GfHost g_gf;
int entity_fn = 0, time_fn = 0;  // stand in for the addresses of CurrentEntityId and ProgramTime
int64_t g_now = 0;

bool KILN_CALL feature(KilnStr n) { return feature_on && std::string(n.ptr, n.len) == "rules.air_jumps"; }
KilnResult KILN_CALL symbol(KilnStr n, uintptr_t* out) {
    const std::string s(n.ptr, n.len);
    if (s == "rules/AirJumpSkill") *out = 0x1000;
    else if (s == "rules/AirJumpCommit") *out = 0x2000;
    else if (s == "rules/AirJumpOffer") *out = 0x3000;
    else if (s == "rules/AirJumpGlideOffer") *out = 0x4000;
    else if (s == "rules/AirJumpGlidePress") *out = 0x5000;
    else if (s == "gameplay/ProgramTime") *out = reinterpret_cast<uintptr_t>(&time_fn);
    else if (s == "world/CurrentEntityId") *out = reinterpret_cast<uintptr_t>(&entity_fn);
    else return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}
const void* KILN_CALL service(KilnStr n, uint32_t) {
    return std::string_view(n.ptr, n.len) == KILN_GATE_FUNCTIONS_SERVICE ? g_gf.table() : nullptr;
}
KilnResult KILN_CALL constant(KilnStr n, int64_t* out) {
    const std::string s(n.ptr, n.len);
    if (s == "players/motion.jumpCount") *out = 0x155;
    else if (s == "players/motion.jumpType") *out = 0x154;
    else if (s == "players/motion.airJumpFrom") *out = 0xb0;
    else if (s == "players/motion.jumpTime") *out = 0xb8;
    else if (s == "players/motion.state") *out = 0x59;
    else if (s == "players/jump.impulseY") *out = 0x3c;
    else if (s == "rules/action.motion") *out = 0x228;
    else return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}
void set_rule(uint32_t e, const KilnRulesPlayer* rule) { store(g_players[e], rule); }

KilnRulesPlayer jumps_rule(uint32_t jumps, float least = 0.0f) {
    auto r = kDefault;
    r.flags = KILN_RULES_AIR_JUMPS;
    r.air_jumps = jumps;
    r.air_jump_speed = least;
    return r;
}

constexpr int64_t kMs = 1'000'000;

// One character's replicated bytes, and what the game does around the hooked places
struct Character {
    uint32_t entity = 3;
    alignas(16) uint8_t motion[0x200]{};
    float velocity[3]{};
    int64_t now = 100'000 * kMs;
    Character() { motion[0x59] = 2; }  // falling
    void set_time(int64_t at, int64_t v) { std::memcpy(motion + at, &v, sizeof v); }
    int64_t time(int64_t at) const { int64_t v; std::memcpy(&v, motion + at, sizeof v); return v; }

    // players/JumpStep as the game runs it, with the skill test's hook in it
    bool double_jump(const uint8_t* m, bool learned) const {
        if (m[0x155] > 1) return false;
        KilnRegisters r{};
        r.rsi = reinterpret_cast<uintptr_t>(m);
        r.rax = learned;
        kiln_rules_air::kBody[kiln_rules_air::kSkill](r);
        if (!(r.rax & 1)) return false;
        int64_t from;
        std::memcpy(&from, m + 0xb0, sizeof from);
        return now - from >= 200 * kMs && now - from <= 850 * kMs;
    }
    // The jump key in the air: the chooser asks the double jump, and the bookkeeping runs if it took it
    bool press(bool learned = false, float impulse_to = 9.0f) {
        void* ctx = &entity;
        alignas(16) uint8_t stack[0x80]{};
        std::memcpy(stack + 0x28, &now, sizeof now);
        KilnRegisters r{};
        r.rdx = reinterpret_cast<uintptr_t>(motion);
        r.rdi = reinterpret_cast<uintptr_t>(&ctx);
        r.rsp = reinterpret_cast<uintptr_t>(stack);
        kiln_rules_air::kBody[kiln_rules_air::kOffer](r);
        if (!double_jump(reinterpret_cast<const uint8_t*>(r.rdx), learned)) return false;
        // the game's bookkeeping: the impulse brings the speed to the jump's, then the hook, then the count. A double jump
        // writes lastJumpTime (0xb8) and leaves takeOffTime (0xb0, what the game's window is measured from)
        const float impulse = impulse_to - velocity[1];
        velocity[1] += impulse;
        set_time(0xb8, now);
        std::memcpy(stack + 0x3c, &impulse, sizeof impulse);
        KilnRegisters c{};
        c.rdi = reinterpret_cast<uintptr_t>(motion);
        c.r15 = reinterpret_cast<uintptr_t>(velocity);
        c.rsp = reinterpret_cast<uintptr_t>(stack);
        c.r12 = 2;
        kiln_rules_air::kBody[kiln_rules_air::kCommit](c);
        ++motion[0x155];
        motion[0x154] = 2;
        return true;
    }
    // The glider's check, every step: it may open only when no jump is there to take
    bool glider_may(bool learned = false) {
        KilnRegisters r{};
        r.rdi = reinterpret_cast<uintptr_t>(motion);
        r.r14 = reinterpret_cast<uintptr_t>(&entity);
        r.rsi = static_cast<uintptr_t>(now);
        kiln_rules_air::kBody[kiln_rules_air::kGlide](r);
        const auto* m = reinterpret_cast<const uint8_t*>(r.rdi);
        return m[0x155] == 0 || !double_jump(m, learned);
    }
    // The glider's button in the action step, `with_jump` when the same key is the jump: the ability test's answer, the
    // hook, then what the check said. True: the glider opens, and the press is used up
    bool glider_opens(bool with_jump = true, bool learned = false) {
        const uint64_t masks[2] = {0, (uint64_t{1} << 37) | (with_jump ? uint64_t{1} << 32 : 0)};
        alignas(16) uint8_t frame[0x240]{};
        const uint8_t* at = motion;
        std::memcpy(frame + 0x228, &at, sizeof at);
        g_now = now;
        KilnRegisters r{};
        r.rax = 1;
        r.r13 = reinterpret_cast<uintptr_t>(masks);
        r.rsi = reinterpret_cast<uintptr_t>(&entity);
        r.rbp = reinterpret_cast<uintptr_t>(frame);
        kiln_rules_air::kBody[kiln_rules_air::kPress](r);
        return (r.rax & 0xff) != 0 && glider_may(learned);
    }
};
}  // namespace

bool kiln_rules_bridge::program_rules(void* ctx, KilnRulesPlayer* out) {
    ++lookups;
    if (throw_lookup) throw 1;
    const uint32_t e = *static_cast<uint32_t*>(ctx);
    if (e == 0) return false;
    if (rules_of(e, out)) return true;
    return local_rules(out) && e == local;
}

int main() {
    namespace air = kiln_rules_air;
    KilnApi api{};
    api.size = sizeof api;
    api.service = &service;
    api.feature = &feature;
    api.symbol = &symbol;
    api.constant = &constant;
    g_gf.custom_resolve = [](std::string_view name, uintptr_t* out) {
        return symbol(KilnStr{name.data(), name.size()}, out) == KILN_OK;
    };
    g_gf.custom_feature = [](std::string_view name) { return feature(KilnStr{name.data(), name.size()}); };
    g_gf.custom_call_with_frame = [](uintptr_t target, KilnCallFrame* f, uint32_t) -> bool {
        if (target != reinterpret_cast<uintptr_t>(&time_fn)) return false;
        std::memcpy(reinterpret_cast<void*>(f->gpr[1]), &g_now, sizeof g_now);
        f->rax = f->gpr[1];
        return true;
    };
    g_gf.rebuild();

    // ---- nobody uses the rule: nothing in the game ----
    std::string off;
    feature_on = false;
    check(air::install(&api, 0, off) == 0 && off.find("rules.air_jumps") != std::string::npos,
          "without rules.air_jumps nothing is available and status says why");
    feature_on = true;
    off.clear();
    const int installs = kiln::test::installs, revokes = kiln::test::revokes;
    check(air::install(&api, 0, off) == KILN_RULES_HOOK2_AIR_JUMPS && off.empty() && kiln::test::installs == installs,
          "with it the rule is available and nothing is hooked at boot");
    air::world_started();
    check(air::tick() == 0 && !air::placed() && kiln::test::installs == installs, "no rule set: no hook");
    {
        auto other = kDefault;
        other.flags = KILN_RULES_GLIDE_BOOST | KILN_RULES_NO_GLIDER;
        set_rule(6, &other);
        check(air::tick() == 0 && !air::placed() && kiln::test::installs == installs, "other rules hook nothing of the jump's");
        set_rule(6, nullptr);
    }
    {
        auto stray = kDefault;
        stray.air_jumps = 5;  // without the flag
        set_rule(6, &stray);
        check(air::tick() == 0 && !air::placed(), "a count without its flag is no rule");
        set_rule(6, nullptr);
    }

    // ---- placed while some rule set has it, out again with the last ----
    auto two = jumps_rule(2);
    set_rule(3, &two);
    check(air::tick() == 1 && air::placed() && kiln::test::installs == installs + 5, "the first rule with AirJumps: five hooks");
    check(air::tick() == 0 && kiln::test::installs == installs + 5, "placed once");
    set_rule(3, nullptr);
    check(air::tick() == 1 && !air::placed() && kiln::test::revokes == revokes + 5, "the last rule gone: the five come out");
    auto fast = kDefault;
    fast.air_jump_speed = 10.0f;
    set_rule(3, &fast);
    check(air::tick() == 1 && air::placed(), "AirJumpSpeed alone places them too");
    set_rule(3, &two);
    check(air::tick() == 0 && air::placed(), "a change between rules keeps them");

    // ---- the rule's player ----
    {
        Character c;
        c.motion[0x155] = 1;  // jumped from the ground
        c.set_time(0xb8, c.now - 3000 * kMs);
        c.set_time(0xb0, c.now - 3000 * kMs);
        check(!c.glider_opens(), "a jump left, one key for both: the press is the jump's");
        check(c.glider_opens(false), "the glider's own key, or a long press: it opens with a jump left");
        check(c.press() && c.motion[0x155] == 2, "a jump in the air without the skill, long after the last");
        c.now += 100 * kMs;
        check(!c.press(), "0.1 s later: too soon");
        c.now += 400 * kMs;
        check(c.press() && c.motion[0x155] == 3, "the second");
        c.now += 1000 * kMs;
        check(!c.press() && !c.press(true) && c.glider_opens(true, true), "a third is refused, learned or not, and the glider opens");
        check(c.motion[0x155] == 3, "a refused jump changes no count");
    }
    {
        Character c;  // walked off a ledge
        c.set_time(0xb0, 0);
        check(!c.glider_opens() && c.glider_opens(false), "falling without a jump: the press of both is a jump, the glider's alone the glider");
        check(c.press() && c.motion[0x155] == 2, "a jump out of a fall counts as one in the air");
        c.now += 500 * kMs;
        check(c.press() && c.motion[0x155] == 3, "and one more");
        c.now += 500 * kMs;
        check(!c.press() && c.glider_opens(), "then none");
    }
    {
        auto none = jumps_rule(0);
        set_rule(3, &none);
        Character c;
        c.motion[0x155] = 1;
        c.set_time(0xb0, c.now - 500 * kMs);
        c.set_time(0xb8, c.now - 500 * kMs);
        check(!c.press(true) && c.glider_opens(true, true), "AirJumps 0: the learned double jump is off and the glider opens");
    }
    {
        auto endless = jumps_rule(250);
        set_rule(3, &endless);
        Character c;
        for (int i = 0; i < 400; ++i) c.now += 300 * kMs, c.press();
        c.now += 300 * kMs;
        check(c.motion[0x155] == 250 && !c.glider_opens() && c.glider_opens(false), "jumps that never run out leave the glider its own press");
        check(c.press() && !c.glider_opens(), "the step that took the jump does not open the glider with the same press");
        c.now += 100 * kMs;
        check(c.glider_opens(), "0.1 s after a jump, too soon for the next: the glider, as in the game");
        throw_lookup = true;
        c.now += 300 * kMs;
        check(c.glider_opens(false), "a fault in the lookup leaves the press to the game");
        throw_lookup = false;
        set_rule(3, &two);
    }

    // ---- the speed of a jump out of a fall ----
    {
        auto r = jumps_rule(1, 10.0f);
        set_rule(3, &r);
        Character c;
        c.velocity[1] = -20.0f;
        check(c.press(false, 6.0f) && c.velocity[1] == 10.0f, "falling at 20: the jump leaves at the rule's 10");
        Character rising;
        rising.motion[0x155] = 1;
        rising.velocity[1] = 2.0f;
        check(rising.press(false, 6.0f) && rising.velocity[1] == 6.0f, "still rising: the game's speed");
    }

    // ---- the game's own jump with only AirJumpSpeed ----
    {
        set_rule(3, &fast);
        Character c;
        c.motion[0x155] = 1;
        c.set_time(0xb0, c.now - 500 * kMs);
        c.velocity[1] = -20.0f;
        check(!c.press(false), "without AirJumps the skill still decides");
        check(c.press(true, 6.0f) && c.velocity[1] == 10.0f && c.motion[0x155] == 2, "the learned jump leaves at the rule's speed");
    }

    // ---- everyone else, and every other state, as the game has it ----
    set_rule(3, &two);
    {
        Character other;
        other.entity = 4;
        other.motion[0x155] = 1;
        other.set_time(0xb0, other.now - 3000 * kMs);
        check(!other.press(false) && !other.press(true), "a player without the rule: the game's window and skill");
        other.set_time(0xb0, other.now - 500 * kMs);
        check(!other.glider_opens(true, true) && !other.glider_opens(false, true), "their glider waits for it, on either key");
        check(!other.press(false) && other.press(true) && other.motion[0x155] == 2 && !other.press(true),
              "and their one learned double jump");
    }
    // walking, sliding, gliding, flying (Kiln's Flight and NoClip), swimming and dead are not Falling
    for (const uint8_t state : {0, 1, 4, 5, 11}) {
        Character c;
        c.motion[0x59] = state;
        c.motion[0x155] = 1;
        c.set_time(0xb0, c.now - 3000 * kMs);
        const std::string what = "state " + std::to_string(state) + ": the game's own jump only";
        check(!c.press(false) && !c.press(true), what.c_str());
    }

    // ---- the server world and a joined player's game, the same presses on the same numbers ----
    {
        auto r = jumps_rule(3, 10.0f);
        set_rule(3, &r);
        Character server, player;
        std::vector<std::string> a, b;
        const auto run = [](Character& c, std::vector<std::string>& log) {
            c.set_time(0xb0, 0);
            c.velocity[1] = -5.0f;
            for (int step = 0; step < 200; ++step) {
                c.now += 40 * kMs;
                c.velocity[1] -= 1.0f;
                const bool jumped = step % 3 == 0 && c.press(false, 8.0f);
                log.push_back(std::to_string(jumped) + " " + std::to_string(c.motion[0x155]) + " " + std::to_string(c.velocity[1]));
            }
        };
        run(server, a);
        set_rule(3, nullptr);
        local = 3;
        store(g_local, &r);
        run(player, b);
        check(a == b && server.motion[0x155] == 4, "the server world's rules and the player's own: the same path step by step");
        store(g_local, nullptr);
        local = 0;
    }

    // ---- faults and a hook that cannot go in ----
    set_rule(3, &two);
    {
        Character c;
        c.motion[0x155] = 1;
        c.set_time(0xb0, c.now - 500 * kMs);
        const uint64_t before = air::faults();
        throw_lookup = true;
        check(c.press(true) && air::faults() == before + 1, "a fault in the lookup: the game's own jump, counted");
        throw_lookup = false;
    }
    set_rule(3, nullptr);
    air::tick();
    off.clear();
    air::install(&api, 0, off);
    air::world_started();
    kiln::test::fail_target = 0x3000;
    set_rule(3, &two);
    const int revoked = kiln::test::revokes;
    check(air::tick() == -1 && !air::placed() && kiln::test::revokes == revoked + 2,
          "one place refuses its hook: the others come out again and the rule stays off");
    check(air::tick() == 0 && !air::placed(), "it is not tried again");
    kiln::test::fail_target = 0;

    std::printf("%s\n", failures ? "air_hook: FAILED" : "air_hook: all passed");
    return failures != 0;
}
