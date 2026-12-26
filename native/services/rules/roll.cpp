// SPDX-License-Identifier: MIT
// gate: binder playerState (rules.noLandingRoll: the character's roll when a glide ends on the ground)
// gate: raw-function rules/LandingRoll* are places inside the player's action step, not functions: two mid hooks
// kiln.rules' NoLandingRoll (feature rules.landing_roll; docs/kiln/services/rules.md "No landing roll"). The places are
// those of Greeneye0's Air Time (MIT, Copyright (c) 2026 Greeneye0).
//
// The player's action step starts a roll of its own when a glide ends on the ground, in two branches, each with its own
// call of abilities/TriggerSequence. rules/LandingRoll* sit right before those calls: for a player with the rule the call
// is stepped over and its 24-byte answer is left empty, as a call that started nothing. The landing itself is the game's.
//
// Rules are keyed on the entity as the glider's are (rules.cpp glide_rules). The hooks are in only while some rule set
// carries NoLandingRoll (tick()); without one the game's code is untouched. Every body runs under a structured-exception
// guard: a fault counts, and the game's own behaviour stands.
#include <windows.h>

#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <string>

#include "creative.h"
#include "kiln_hook.hpp"

namespace kiln_rules_roll {
namespace {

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

enum Site { kFirst, kSecond, kSites };
const char* const kSiteName[kSites] = {"rules/LandingRoll", "rules/LandingRollOther"};
// From the place (the store of the trigger, 7 bytes) to the instruction after the call (5 bytes)
constexpr uintptr_t kPastCall = 12;
constexpr size_t kAnswer = 24;  // abilities/TriggerSequence's result

uintptr_t g_site[kSites]{};
kiln::MidHook2 g_hook[kSites];
std::atomic<bool> g_ready{false}, g_world{false}, g_placed{false}, g_failed{false};
std::atomic<uint64_t> g_rolls{0}, g_faults{0};
std::atomic<bool> g_told{false};

// rcx = the call's answer, r13 = the ProgramContext
template <int Where>
void roll_body(KilnRegisters& r) {
    if (!kiln_rules_bridge::any_landing_roll()) return;
    auto* ctx = reinterpret_cast<void*>(r.r13);
    auto* answer = reinterpret_cast<void*>(r.rcx);
    if (!ctx || !answer) return;
    KilnRulesPlayer rules;
    if (!kiln_rules_bridge::program_rules(ctx, &rules) || !(rules.flags & KILN_RULES_NO_LANDING_ROLL)) return;
    std::memset(answer, 0, kAnswer);
    r.rax = r.rcx;
    r.rip = g_site[Where] + kPastCall;
    g_rolls.fetch_add(1, std::memory_order_relaxed);
    if (!g_told.exchange(true)) logf(KILN_LOG_INFO, "no landing roll: the first one left out by a rule");
}

template <void (*Body)(KilnRegisters&)>
void guarded(KilnRegisters& r) {
    __try {
        Body(r);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        g_faults.fetch_add(1, std::memory_order_relaxed);
    }
}
void (*const kBody[kSites])(KilnRegisters&) = {&guarded<roll_body<kFirst>>, &guarded<roll_body<kSecond>>};

void revoke() {
    for (auto& h : g_hook) h.revoke();
}

}  // namespace

uint64_t rolls() { return g_rolls.load(std::memory_order_relaxed); }
uint64_t faults() { return g_faults.load(std::memory_order_relaxed); }
bool placed() { return g_placed.load(std::memory_order_relaxed); }

uint32_t install(const KilnApi* api, KilnOwner owner, std::string& off) {
    g_api = api;
    g_owner = owner;
    revoke();
    g_ready.store(false);
    g_placed.store(false);
    g_failed.store(false);
    bool ok = api && api->feature(KilnStr{"rules.landing_roll", 18});
    for (int i = 0; ok && i < kSites; ++i)
        ok = api->symbol(KilnStr{kSiteName[i], std::strlen(kSiteName[i])}, &g_site[i]) == KILN_OK && g_site[i];
    if (!ok) {
        off += off.empty() ? "no landing roll (rules.landing_roll)" : ", no landing roll (rules.landing_roll)";
        return 0;
    }
    g_ready.store(true);
    logf(KILN_LOG_INFO, "no landing roll: the roll's two places found; hooked while a rule set has NoLandingRoll (until "
         "then the game's code is untouched)");
    return KILN_RULES_HOOK2_LANDING_ROLL;
}

void world_started() { g_world.store(true, std::memory_order_relaxed); }

int tick() {
    if (!g_ready.load(std::memory_order_relaxed)) return 0;
    const bool want = g_world.load(std::memory_order_relaxed) && kiln_rules_bridge::any_landing_roll();
    if (want == g_placed.load(std::memory_order_relaxed)) return 0;
    if (!want) {
        revoke();
        g_placed.store(false);
        logf(KILN_LOG_INFO, "no landing roll: no rule set has it now, the roll's hooks are out");
        return 1;
    }
    if (g_failed.load(std::memory_order_relaxed)) return 0;
    for (int i = 0; i < kSites; ++i) {
        if (g_hook[i].install(g_api, g_owner, g_site[i], kBody[i], kSiteName[i])) continue;
        logf(KILN_LOG_ERROR, "no landing roll: hooking %s failed (%s); NoLandingRoll stays off", kSiteName[i], g_hook[i].error());
        revoke();
        g_failed.store(true);
        return -1;
    }
    g_placed.store(true);
    logf(KILN_LOG_INFO, "no landing roll: the roll's two places hooked (a rule set has it)");
    return 1;
}

}  // namespace kiln_rules_roll
