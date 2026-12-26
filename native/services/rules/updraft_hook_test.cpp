// SPDX-License-Identifier: MIT
// Execute the production updraft hooks (updraft.cpp, updraft_math.h) on fake frames of the game's two places, with the
// real rule snapshots (rules.cpp's store and counters). First of all: no rule, no hook.
#define KILN_RULES_HOST_TEST
#include "rules.cpp"
#include "updraft.cpp"
#include "fake_gf.h"

#include <string>
#include <vector>

namespace {
int failures = 0;
bool throw_lookup = false;
void check(bool ok, const char* why) { std::printf("%s %s\n", ok ? "PASS" : "FAIL", why); failures += !ok; }
uint32_t local = 0;
bool feature_on = true, data_ready = true;
kiln_rules_test::GfHost g_gf;
int entity_fn = 0, time_fn = 0;  // stand in for the game's functions
int64_t g_now = 100'000'000'000;
constexpr uint32_t kUpdraftSequence = 0x48845200;

bool KILN_CALL feature(KilnStr n) { return feature_on && std::string(n.ptr, n.len) == "rules.updrafts"; }
KilnResult KILN_CALL symbol(KilnStr n, uintptr_t* out) {
    const std::string s(n.ptr, n.len);
    if (s == "rules/UpdraftSpent") *out = 0x5000;
    else if (s == "rules/UpdraftStart") *out = 0x6000;
    else if (s == "world/CurrentEntityId") *out = reinterpret_cast<uintptr_t>(&entity_fn);
    else if (s == "gameplay/ProgramTime") *out = reinterpret_cast<uintptr_t>(&time_fn);
    else return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}
KilnResult KILN_CALL constant(KilnStr n, int64_t* out) {
    if (std::string(n.ptr, n.len) != "players/motion.flags") return KILN_ERR_NOT_FOUND;
    *out = 0xf8;
    return KILN_OK;
}
KilnResult KILN_CALL find(uint32_t section, KilnStr key, KilnGdEntry* out) {
    if (!data_ready || section != KILN_GD_SEQUENCES || std::string(key.ptr, key.len) != "Movement_Tool_HangGlider_Updraft_Skill")
        return KILN_ERR_NOT_FOUND;
    out->id = kUpdraftSequence;
    return KILN_OK;
}
KilnGamedataApi g_data{};
const void* KILN_CALL service(KilnStr n, uint32_t) {
    if (std::string_view(n.ptr, n.len) == KILN_GATE_FUNCTIONS_SERVICE) return g_gf.table();
    if (std::string_view(n.ptr, n.len) == KILN_GAMEDATA_SERVICE) return &g_data;
    return nullptr;
}
void set_rule(uint32_t e, const KilnRulesPlayer* rule) { store(g_players[e], rule); }
KilnRulesPlayer updrafts_rule(uint32_t n) {
    auto r = kDefault;
    r.flags = KILN_RULES_UPDRAFTS;
    r.updrafts = n;
    return r;
}

constexpr int64_t kS = 1'000'000'000;

// One character gliding: its replicated flags, and the game's updraft branch around the hooked places
struct Character {
    uint32_t entity = 3;
    alignas(16) uint8_t motion[0x200]{};
    int lifts = 0;
    std::vector<uint32_t> sequences;  // what StartSequence was called with: 0 = the game's choice by the jump trigger
    // jump pressed while gliding at `now`
    bool press(int64_t now) {
        g_now = now;
        void* ctx = &entity;
        KilnRegisters r{};
        r.rax = reinterpret_cast<uintptr_t>(motion);
        r.rsi = reinterpret_cast<uintptr_t>(ctx);
        kiln_rules_updraft::kBody[kiln_rules_updraft::kSpent](r);
        if (reinterpret_cast<const uint8_t*>(r.rax)[0xf8] & 0x40) return false;  // the game's test
        alignas(16) uint8_t stack[0x80]{};
        const uint16_t jump = 10;
        std::memcpy(stack + 0x20, &jump, sizeof jump);
        stack[0x28] = 32;
        KilnRegisters c{};
        c.rsi = reinterpret_cast<uintptr_t>(ctx);
        c.rsp = reinterpret_cast<uintptr_t>(stack);
        c.r9 = 0;
        kiln_rules_updraft::kBody[kiln_rules_updraft::kStart](c);
        uint16_t trigger = 0;
        std::memcpy(&trigger, stack + 0x20, sizeof trigger);
        // the game: the first of a flight is chosen by the jump trigger; a named sequence starts with the external one
        const bool first = c.r9 == 0 && trigger == 10 && !(motion[0xf8] & 0x40);
        const bool named = c.r9 == kUpdraftSequence && trigger == 24;
        if (!first && !named) return false;
        sequences.push_back(static_cast<uint32_t>(c.r9));
        motion[0xf8] |= 0x40;
        ++lifts;
        return true;
    }
    void land() { motion[0xf8] &= ~0x40; }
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
    namespace up = kiln_rules_updraft;
    g_data.header.size = sizeof g_data;
    g_data.header.version = KILN_GAMEDATA_VERSION;
    g_data.find = &find;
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
    check(up::install(&api, 0, off) == 0 && off.find("rules.updrafts") != std::string::npos,
          "without rules.updrafts nothing is available and status says why");
    feature_on = true;
    off.clear();
    const int installs = kiln::test::installs, revokes = kiln::test::revokes;
    check(up::install(&api, 0, off) == KILN_RULES_HOOK2_UPDRAFTS && off.empty() && kiln::test::installs == installs,
          "with it the rule is available and nothing is hooked at boot");
    up::world_started();
    check(up::tick() == 0 && !up::placed() && kiln::test::installs == installs, "no rule set: no hook");
    {
        auto other = kDefault;
        other.flags = KILN_RULES_AIR_JUMPS | KILN_RULES_GLIDE_BOOST;
        other.updrafts = 5;  // without its flag
        set_rule(6, &other);
        check(up::tick() == 0 && !up::placed() && kiln::test::installs == installs, "other rules hook nothing of the updraft's");
        set_rule(6, nullptr);
    }
    auto three = updrafts_rule(3);
    set_rule(3, &three);
    check(up::tick() == 1 && up::placed() && kiln::test::installs == installs + 2, "the first rule with it: two hooks");
    set_rule(3, nullptr);
    check(up::tick() == 1 && !up::placed() && kiln::test::revokes == revokes + 2, "the last rule gone: both come out");
    set_rule(3, &three);
    up::tick();

    // ---- three updrafts in one flight ----
    {
        Character c;
        check(c.press(10 * kS) && c.sequences.back() == 0, "the first is the game's own");
        check(!c.press(10 * kS + kS / 2), "half a second later: none");
        check(c.press(12 * kS) && c.sequences.back() == kUpdraftSequence, "the second is named: the updraft sequence");
        check(c.press(14 * kS) && c.lifts == 3, "the third");
        check(!c.press(16 * kS) && c.motion[0xf8] == 0x40, "no fourth, and the character's flags are the game's");
        c.land();
        check(c.press(30 * kS) && c.sequences.back() == 0 && c.press(32 * kS), "after landing: from the start");
    }
    {
        auto none = updrafts_rule(0);
        set_rule(3, &none);
        Character c;
        check(!c.press(40 * kS) && c.motion[0xf8] == 0, "UpdraftsPerFlight 0: none, and nothing written");
        set_rule(3, &three);
    }
    // another player, without the rule: the game's one
    {
        Character other;
        other.entity = 4;
        check(other.press(50 * kS) && !other.press(52 * kS) && !other.press(54 * kS), "a player without the rule: one");
    }
    // ---- the server world and a joined player's game: the same presses, the same updrafts ----
    {
        Character server, player;
        std::vector<bool> a, b;
        const auto run = [](Character& c, std::vector<bool>& log, int64_t start) {
            for (int i = 0; i < 40; ++i) {
                if (i == 25) c.land();
                log.push_back(c.press(start + i * kS / 2));
            }
        };
        set_rule(3, &three);
        server.entity = 3;
        run(server, a, 100 * kS);
        set_rule(3, nullptr);
        local = 9;
        store(g_local, &three);
        player.entity = 9;
        run(player, b, 100 * kS);
        check(a == b && server.lifts == 6, "the same path step by step (three a flight, two flights)");
        store(g_local, nullptr);
        local = 0;
    }
    // ---- until the game's data names the sequence, the game's one ----
    {
        set_rule(3, &three);
        data_ready = false;
        off.clear();
        up::install(&api, 0, off);
        up::world_started();
        up::tick();
        Character c;
        check(c.press(200 * kS) && !c.press(202 * kS), "without the sequence: the first, then the game's no");
        data_ready = true;
        for (int i = 0; i < 61; ++i) up::tick();
        check(c.press(204 * kS) && c.sequences.back() == kUpdraftSequence, "found on a later tick: repeats work");
    }
    // ---- faults ----
    {
        Character c;
        c.motion[0xf8] = 0x40;
        const uint64_t before = up::faults();
        throw_lookup = true;
        check(!c.press(300 * kS) && up::faults() == before + 1, "a fault in the lookup: the game's own answer, counted");
        throw_lookup = false;
    }
    set_rule(3, nullptr);
    up::tick();

    std::printf("%s\n", failures ? "updraft_hook: FAILED" : "updraft_hook: all passed");
    return failures != 0;
}
