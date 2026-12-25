// SPDX-License-Identifier: MIT
// gate: binder playerState (rules.updraftsPerFlight: the character's updrafts from one flight)
// gate: raw-function rules/Updraft* are places inside the player's action step, not functions: two mid hooks
// kiln.rules' UpdraftsPerFlight (feature rules.updrafts; docs/kiln/services/rules.md "Updrafts per flight"). The method
// is Greeneye0's Air Time's (MIT, Copyright (c) 2026 Greeneye0).
//
// The game starts the glider's updraft when jump is pressed while gliding and the character's
// LocomotionFlags.IsUpdraftDepleted is clear, and keeps it set until it gives the updraft back. rules/UpdraftSpent is that
// test: for a player with the rule it is shown a byte of this thread's own saying what the rule allows (updraft_math.h
// decide); the character's component is not written. A second updraft also has to be asked for by name: after the first,
// the game's selector picks none for the jump press, so rules/UpdraftStart, right before abilities/StartSequence, names
// the updraft sequence (kiln.gamedata finds its number) with the external trigger.
//
// Rules are keyed on the entity as the glider's are (rules.cpp glide_rules): the server world's per-entity rules, else
// the local player's for the local player. The hooks are in only while some rule set carries UpdraftsPerFlight (tick());
// without one the game's code is untouched. Every body runs under a structured-exception guard: a fault counts, and the
// game's own behaviour stands.
#include <windows.h>

#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <string>
#include <utility>

#include "creative.h"
#include "game_functions/gameplay.g.h"
#include "game_functions/world.g.h"
#include "kiln_hook.hpp"
#include "services/kiln_gamedata.h"
#include "updraft_math.h"

namespace kiln_rules_updraft {
namespace {

namespace gf = kiln::gate::functions;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;

void logf(int level, const char* fmt, ...) {
    char b[512];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    if (n > 0) kiln_rules_bridge::log(level, b);
}

bool sym(const char* name, uintptr_t* out) {
    *out = 0;
    return g_api->symbol(KilnStr{name, std::strlen(name)}, out) == KILN_OK && *out;
}
bool cst(const char* name, int64_t* out) { return g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK; }
bool feat(const char* name) { return g_api->feature(KilnStr{name, std::strlen(name)}); }

struct Offsets {
    int64_t flags = 0;  // DynamicLocomotion.flags
} O;
// The updraft skill's action sequence, by the name the game's data gives it
constexpr char kSequence[] = "Movement_Tool_HangGlider_Updraft_Skill";
constexpr uint32_t kLookEvery = 60;  // ticks between two looks for it

std::atomic<uint32_t> g_sequence{0};
uint32_t g_looked = 0;  // tick thread

// The flights of a few characters. The lock is held for a few reads, so a job worker tries again for a moment: the
// server's step and the player's game would part over a press only one of them allowed. It never waits longer than that;
// then the game's own behaviour stands
struct Slot {
    uint32_t entity = 0;
    uint64_t used = 0;
    kiln_updraft::Flight flight;
};
constexpr size_t kSlots = 64;
Slot g_slots[kSlots];
uint64_t g_clock = 0;
std::atomic_flag g_lock = ATOMIC_FLAG_INIT;
constexpr int kLockTries = 4096;  // kiln-game-value: not a game value: some microseconds
bool take_lock() {
    for (int i = 0; i < kLockTries; ++i)
        if (!g_lock.test_and_set(std::memory_order_acquire)) return true;
    return false;
}

Slot& slot_of(uint32_t entity) {  // under g_lock
    Slot* oldest = &g_slots[0];
    for (auto& s : g_slots) {
        if (s.entity == entity) {
            s.used = ++g_clock;
            return s;
        }
        if (s.used < oldest->used) oldest = &s;
    }
    *oldest = Slot{entity, ++g_clock, {}};
    return *oldest;
}

// What the start site does for the press the test just allowed, on the same thread
struct Press {
    bool armed = false, repeat = false;
    uint32_t entity = 0;
    int64_t now = 0;
    const void* ctx = nullptr;
};
thread_local Press t_press;
thread_local uint8_t t_shown = 0;  // the flags byte the game's test is shown

enum Site { kSpent, kStart, kSites };
const char* const kSiteName[kSites] = {"rules/UpdraftSpent", "rules/UpdraftStart"};
uintptr_t g_site[kSites]{};
kiln::MidHook2 g_hook[kSites];
std::atomic<bool> g_ready{false}, g_world{false}, g_placed{false}, g_failed{false};

struct Stats {
    std::atomic<uint64_t> updrafts{0}, repeats{0}, faults{0};
} S;
std::atomic<bool> g_told{false};

// The test of IsUpdraftDepleted: rax = the DynamicLocomotion, rsi = the ProgramContext
void spent_body(KilnRegisters& r) {
    t_press = {};
    if (!kiln_rules_bridge::any_updraft()) return;
    auto* ctx = reinterpret_cast<void*>(r.rsi);
    const auto* motion = reinterpret_cast<const uint8_t*>(r.rax);
    if (!ctx || !motion) return;
    KilnRulesPlayer rules;
    if (!kiln_rules_bridge::program_rules(ctx, &rules) || !(rules.flags & KILN_RULES_UPDRAFTS)) return;
    const uint32_t entity = kiln_rules_bridge::program_entity(ctx);
    int64_t now = 0;
    if (!entity || !gf::gameplay::programTime::call(g_owner, ctx, &now).ok()) return;
    const uint8_t flags = motion[O.flags];
    if (!take_lock()) return;
    kiln_updraft::Decision d =
        kiln_updraft::decide(slot_of(entity).flight, (flags & kiln_updraft::kSpentBit) != 0, now, rules.updrafts);
    g_lock.clear(std::memory_order_release);
    if (d.repeat && g_sequence.load(std::memory_order_relaxed) == 0) d.allowed = false;  // nothing to name: the game's one
    t_shown = static_cast<uint8_t>(d.allowed ? flags & ~kiln_updraft::kSpentBit : flags | kiln_updraft::kSpentBit);
    r.rax = reinterpret_cast<uintptr_t>(&t_shown) - static_cast<uintptr_t>(O.flags);
    if (d.allowed) t_press = {true, d.repeat, entity, now, ctx};
}

// Right before abilities/StartSequence: r9d = the sequence, [rsp+0x20] = the trigger, [rsp+0x28] = the input (the
// call's fifth and sixth argument), rsi = the ProgramContext
void start_body(KilnRegisters& r) {
    const Press p = std::exchange(t_press, Press{});
    if (!p.armed || p.ctx != reinterpret_cast<const void*>(r.rsi)) return;
    if (p.repeat) {
        const uint32_t sequence = g_sequence.load(std::memory_order_relaxed);
        // kiln-game-value: kept: the call's 5th argument slot (the 6th below), held by the sigdb pattern's bytes (lane
        // v1-gg-l7-move)
        auto* trigger = reinterpret_cast<uint16_t*>(r.rsp + 0x20);
        // kiln-game-value: kept: the call's 6th argument slot, held by the sigdb pattern's bytes (lane v1-gg-l7-move)
        const uint8_t input = *reinterpret_cast<const uint8_t*>(r.rsp + 0x28);
        if (!sequence || static_cast<uint32_t>(r.r9) != 0 || *trigger != kiln_updraft::kTriggerJump ||
            input != kiln_updraft::kInputJump)
            return;
        r.r9 = sequence;
        *trigger = kiln_updraft::kTriggerExternal;
        S.repeats.fetch_add(1, std::memory_order_relaxed);
    }
    if (take_lock()) {
        kiln_updraft::record(slot_of(p.entity).flight, p.now);
        g_lock.clear(std::memory_order_release);
    }
    S.updrafts.fetch_add(1, std::memory_order_relaxed);
    if (!g_told.exchange(true))
        logf(KILN_LOG_INFO, "updrafts per flight: first one by a rule (%s)", p.repeat ? "a repeat" : "the first of a flight");
}

template <void (*Body)(KilnRegisters&)>
void guarded(KilnRegisters& r) {
    __try {
        Body(r);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        S.faults.fetch_add(1, std::memory_order_relaxed);
    }
}
void (*const kBody[kSites])(KilnRegisters&) = {&guarded<spent_body>, &guarded<start_body>};

void revoke() {
    for (auto& h : g_hook) h.revoke();
}

// The updraft sequence's number: kiln.gamedata has the game's data only some time into a world
void find_sequence() {
    if (g_sequence.load(std::memory_order_relaxed) != 0 || (g_looked++ % kLookEvery) != 0 || !g_api->service) return;
    const auto* data = static_cast<const KilnGamedataApi*>(
        g_api->service(KilnStr{KILN_GAMEDATA_SERVICE, sizeof(KILN_GAMEDATA_SERVICE) - 1}, KILN_GAMEDATA_VERSION));
    if (!data || data->header.size < offsetof(KilnGamedataApi, find) + sizeof(data->find) || !data->find) return;
    KilnGdEntry entry{};
    entry.size = sizeof entry;
    if (data->find(KILN_GD_SEQUENCES, KilnStr{kSequence, sizeof(kSequence) - 1}, &entry) != KILN_OK || entry.id == 0) return;
    g_sequence.store(entry.id, std::memory_order_relaxed);
    logf(KILN_LOG_INFO, "updrafts per flight: the updraft sequence is %s (0x%08x)", kSequence, entry.id);
}

}  // namespace

uint64_t updrafts() { return S.updrafts.load(std::memory_order_relaxed); }
uint64_t faults() { return S.faults.load(std::memory_order_relaxed); }
bool placed() { return g_placed.load(std::memory_order_relaxed); }

uint32_t install(const KilnApi* api, KilnOwner owner, std::string& off) {
    g_api = api;
    g_owner = owner;
    if (!gf::bound() && api) gf::bind_from(api);
    revoke();
    g_ready.store(false);
    g_placed.store(false);
    g_failed.store(false);
    g_sequence.store(0);
    g_looked = 0;
    bool ok = feat("rules.updrafts") && gf::world::currentEntityId::is_resolved() &&
              gf::gameplay::programTime::is_resolved() && cst("players/motion.flags", &O.flags);
    ok = ok && O.flags >= 0 && O.flags < 0x1000;
    for (int i = 0; i < kSites; ++i) ok = ok && sym(kSiteName[i], &g_site[i]);
    if (!ok) {
        off += off.empty() ? "updrafts per flight (rules.updrafts)" : ", updrafts per flight (rules.updrafts)";
        return 0;
    }
    g_ready.store(true);
    logf(KILN_LOG_INFO, "updrafts per flight: the updraft's places found; hooked while a rule set has UpdraftsPerFlight "
         "(until then the game's code is untouched)");
    return KILN_RULES_HOOK2_UPDRAFTS;
}

void world_started() { g_world.store(true, std::memory_order_relaxed); }

int tick() {
    if (!g_ready.load(std::memory_order_relaxed)) return 0;
    const bool want = g_world.load(std::memory_order_relaxed) && kiln_rules_bridge::any_updraft();
    if (want) find_sequence();
    if (want == g_placed.load(std::memory_order_relaxed)) return 0;
    if (!want) {
        revoke();
        g_placed.store(false);
        logf(KILN_LOG_INFO, "updrafts per flight: no rule set has them now, the updraft's hooks are out");
        return 1;
    }
    if (g_failed.load(std::memory_order_relaxed)) return 0;
    for (int i = 0; i < kSites; ++i) {
        if (g_hook[i].install(g_api, g_owner, g_site[i], kBody[i], kSiteName[i])) continue;
        logf(KILN_LOG_ERROR, "updrafts per flight: hooking %s failed (%s); UpdraftsPerFlight stays off", kSiteName[i],
             g_hook[i].error());
        revoke();
        g_failed.store(true);
        return -1;
    }
    g_placed.store(true);
    logf(KILN_LOG_INFO, "updrafts per flight: the updraft's two places hooked (a rule set has them)");
    return 1;
}

}  // namespace kiln_rules_updraft
