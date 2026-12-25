// SPDX-License-Identifier: MIT
// gate: binder playerState (rules.airJumps, rules.airJumpSpeed: the character's jumps in the air)
// gate: raw-function rules/AirJump* are places inside the jump chooser, the glider's check, the double jump and the jump's bookkeeping, not functions: four mid hooks
// kiln.rules' AirJumps and AirJumpSpeed (feature rules.air_jumps; docs/kiln/services/rules.md "Jumps in the air").
// The method is Greeneye0's Air Time's (MIT, Copyright (c) 2026 Greeneye0).
//
// The game has one jump in the air, its double jump (players/JumpStep): it wants the skill, at most one jump behind the
// character and 0.2 to 0.85 s since it. Two places ask it: the jump-type chooser, and the glider's may-I-open check,
// which keeps the glider shut while a jump is possible. For a player with AirJumps both are shown a copy of the
// character's DynamicLocomotion saying what the rule says (air_math.h offer): rules/AirJumpOffer and
// rules/AirJumpGlideOffer swap the pointer, rules/AirJumpSkill answers "learned" for that copy and only for it, and
// rules/AirJumpCommit makes a jump out of a fall count as one in the air (and holds AirJumpSpeed). The game's own
// component is written by the game's own code. Both the server world and the player's prediction run these, on the same
// replicated state and the same rule, so they answer alike.
//
// Rules are keyed on the entity as the glider's are (rules.cpp glide_rules): the server world's per-entity rules, else
// the local player's for the local player. The hooks are in only while some rule set carries AirJumps or AirJumpSpeed
// (tick()); without one the game's code is untouched. Every body runs under a structured-exception guard: a fault counts,
// and the game's own jump stands.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <string>
#include <utility>

#include "air_math.h"
#include "creative.h"
#include "game_functions/world.g.h"
#include "kiln_hook.hpp"

namespace kiln_rules_air {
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
    int64_t count = 0, type = 0, from = 0, time = 0, state = 0;  // DynamicLocomotion
    int64_t impulse_y = 0;                                       // rsp + this at the bookkeeping
} O;
// Bytes of the component the double jump reads: up to and including its count
// kiln-game-value: not a game value: Kiln's own copy size; the install check refuses a build with a field past it
inline constexpr size_t kCopy = 0x200;

thread_local uint8_t t_motion[kCopy];
// Set by the chooser for the jump it is about to ask for, used by the bookkeeping that follows on the same thread
struct Grant {
    const uint8_t* motion = nullptr;
    float least = 0.0f;  // AirJumpSpeed (0: the game's)
    bool counted = false;  // AirJumps: a jump out of a fall counts as one in the air
};
thread_local Grant t_grant;

enum Site { kSkill, kCommit, kOffer, kGlide, kSites };
const char* const kSiteName[kSites] = {"rules/AirJumpSkill", "rules/AirJumpCommit", "rules/AirJumpOffer", "rules/AirJumpGlideOffer"};
uintptr_t g_site[kSites]{};
kiln::MidHook2 g_hook[kSites];
std::atomic<bool> g_ready{false}, g_world{false}, g_placed{false}, g_failed{false};

struct Stats {
    std::atomic<uint64_t> offered{0}, jumps{0}, faults{0};
} S;
std::atomic<bool> g_told{false};

template <class T>
T load(uintptr_t at) {
    T v{};
    std::memcpy(&v, reinterpret_cast<const void*>(at), sizeof v);
    return v;
}

// The rules of the program's current player that say anything about jumps in the air
bool air_rules(void* ctx, KilnRulesPlayer* out) {
    return ctx && kiln_rules_bridge::program_rules(ctx, out) &&
           ((out->flags & KILN_RULES_AIR_JUMPS) || out->air_jump_speed > 0.0f);
}

// What the double jump is shown instead of `motion`, per the rule's count
const uint8_t* copy_offer(const uint8_t* motion, int64_t now, uint32_t jumps) {
    std::memset(t_motion, 0, sizeof t_motion);
    std::memcpy(t_motion, motion, static_cast<size_t>(O.count) + 1);
    // the game measures from the take-off, which a double jump does not write; lastJumpTime is written by every jump
    const auto at = reinterpret_cast<uintptr_t>(motion);
    const int64_t last = std::max(load<int64_t>(at + O.from), load<int64_t>(at + O.time));
    const auto o = kiln_air::offer(motion[O.count], last, now, jumps);
    t_motion[O.count] = o.count;
    std::memcpy(t_motion + O.from, &o.from, sizeof o.from);
    if (o.allowed) S.offered.fetch_add(1, std::memory_order_relaxed);
    return t_motion;
}

// The chooser, about to call the double jump: rdx = the motion, [rsp+0x28] = now, [rdi] = the ProgramContext
void offer_body(KilnRegisters& r) {
    t_grant = {};
    if (!kiln_rules_bridge::any_air() || !r.rdi) return;
    const auto* motion = reinterpret_cast<const uint8_t*>(r.rdx);
    // falling only: on the ground, sliding, swimming, climbing, gliding, flying or dead, the game's own rules stand
    if (!motion || motion[O.state] != kiln_air::kStateFalling) return;
    KilnRulesPlayer rules;
    if (!air_rules(*reinterpret_cast<void**>(r.rdi), &rules)) return;
    const bool counted = (rules.flags & KILN_RULES_AIR_JUMPS) != 0;
    // kiln-game-value: kept: the 6th argument's stack slot at the chooser's call, held by the sigdb pattern's bytes
    // (lane v1-gg-l7-move)
    if (counted) r.rdx = reinterpret_cast<uintptr_t>(copy_offer(motion, load<int64_t>(r.rsp + 0x28), rules.air_jumps));
    t_grant = {motion, rules.air_jump_speed, counted};
}

// The glider's check, about to read the jump count (the character falls): rdi = the motion, r14 = the ProgramContext,
// rsi = now. A jump the rule allows keeps the glider shut, as the game's double jump does
void glide_body(KilnRegisters& r) {
    if (!kiln_rules_bridge::any_air()) return;
    const auto* motion = reinterpret_cast<const uint8_t*>(r.rdi);
    if (!motion) return;
    KilnRulesPlayer rules;
    if (!air_rules(reinterpret_cast<void*>(r.r14), &rules) || !(rules.flags & KILN_RULES_AIR_JUMPS)) return;
    r.rdi = reinterpret_cast<uintptr_t>(copy_offer(motion, static_cast<int64_t>(r.rsi), rules.air_jumps));
}

// After the double jump's skill test: al = learned. rsi = the motion it was given: our copy, so the rule asked
void skill_body(KilnRegisters& r) {
    if (r.rsi == reinterpret_cast<uintptr_t>(t_motion)) r.rax |= 1;
}

// The jump's bookkeeping, before it counts: rdi = the motion, r15 = the velocity (impulse added), r12b = the JumpType
void commit_body(KilnRegisters& r) {
    const Grant g = std::exchange(t_grant, Grant{});
    auto* motion = reinterpret_cast<uint8_t*>(r.rdi);
    if (!g.motion || motion != g.motion || !kiln_air::air_jump_type(static_cast<uint8_t>(r.r12))) return;
    if (g.counted) motion[O.count] = kiln_air::count_before(motion[O.count]);
    if (g.least > 0.0f && r.r15) {
        const float impulse = load<float>(r.rsp + static_cast<uintptr_t>(O.impulse_y));
        // kiln-game-value: not a game value: y is the second float of a float3 (x, y, z)
        const float after = load<float>(r.r15 + 4);
        const float want = kiln_air::speed_after(after, impulse, g.least);
        if (want != after) std::memcpy(reinterpret_cast<void*>(r.r15 + 4), &want, sizeof want);  // kiln-game-value: not a game value: the same float
    }
    S.jumps.fetch_add(1, std::memory_order_relaxed);
    if (!g_told.exchange(true))
        logf(KILN_LOG_INFO, "jumps in the air: first one by a rule (jump type %u, %u in the air now)",
             static_cast<unsigned>(r.r12 & 0xff), static_cast<unsigned>(kiln_air::used(motion[O.count]) + 1));
}

template <void (*Body)(KilnRegisters&)>
void guarded(KilnRegisters& r) {
    __try {
        Body(r);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        S.faults.fetch_add(1, std::memory_order_relaxed);
    }
}
void (*const kBody[kSites])(KilnRegisters&) = {&guarded<skill_body>, &guarded<commit_body>, &guarded<offer_body>,
                                                &guarded<glide_body>};

void revoke() {
    for (auto& h : g_hook) h.revoke();
}

}  // namespace

uint64_t jumps() { return S.jumps.load(std::memory_order_relaxed); }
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
    bool ok = feat("rules.air_jumps") && gf::world::currentEntityId::is_resolved() && cst("players/motion.jumpCount", &O.count) &&
              cst("players/motion.jumpType", &O.type) && cst("players/motion.airJumpFrom", &O.from) &&
              cst("players/motion.jumpTime", &O.time) && cst("players/motion.state", &O.state) &&
              cst("players/jump.impulseY", &O.impulse_y);
    // the copy the double jump is shown ends at the count: every byte it reads is before it
    ok = ok && O.count >= 0x100 && O.count < static_cast<int64_t>(kCopy) && O.type >= 0 && O.type < O.count && O.state >= 0 &&
         O.state < O.count && O.from >= 0 && O.from + 8 <= O.count && O.time >= 0 && O.time + 8 <= O.count &&
         O.impulse_y >= 0 && O.impulse_y < 0x80;
    for (int i = 0; i < kSites; ++i) ok = ok && sym(kSiteName[i], &g_site[i]);
    if (!ok) {
        off += off.empty() ? "jumps in the air (rules.air_jumps)" : ", jumps in the air (rules.air_jumps)";
        return 0;
    }
    g_ready.store(true);
    logf(KILN_LOG_INFO, "jumps in the air: the double jump's places found; hooked while a rule set has AirJumps or AirJumpSpeed "
         "(until then the game's code is untouched)");
    return KILN_RULES_HOOK2_AIR_JUMPS;
}

void world_started() { g_world.store(true, std::memory_order_relaxed); }

int tick() {
    if (!g_ready.load(std::memory_order_relaxed)) return 0;
    const bool want = g_world.load(std::memory_order_relaxed) && kiln_rules_bridge::any_air();
    if (want == g_placed.load(std::memory_order_relaxed)) return 0;
    if (!want) {
        revoke();
        g_placed.store(false);
        logf(KILN_LOG_INFO, "jumps in the air: no rule set has them now, the jump's hooks are out");
        return 1;
    }
    if (g_failed.load(std::memory_order_relaxed)) return 0;
    for (int i = 0; i < kSites; ++i) {
        if (g_hook[i].install(g_api, g_owner, g_site[i], kBody[i], kSiteName[i])) continue;
        logf(KILN_LOG_ERROR, "jumps in the air: hooking %s failed (%s); AirJumps stays off", kSiteName[i], g_hook[i].error());
        revoke();
        g_failed.store(true);
        return -1;
    }
    g_placed.store(true);
    logf(KILN_LOG_INFO, "jumps in the air: the jump's four places hooked (a rule set has them)");
    return 1;
}

}  // namespace kiln_rules_air
