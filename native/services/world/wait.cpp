// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.world's landing wait: at one place of the game's teleport apply system a traveller whose destination is not loaded is left for the next step; the writes are that step's next instruction and, when a wait ran out, the pending teleport's applied flag)
// The landing wait (kiln.world.travel's WAIT part, since 1.0): wait_core.h decides, here it meets the game. Leaving a
// traveller for the next step to let the destination load was shown by Embervale Teleport, Town Portals and Hollow
// Halls Progression (Greeneye0, MIT). Kiln does it after the game has set the player's second streaming point at the
// destination, so the game loads it, which is what its own ground search does while it has no answer
// (docs/re/world.md "Landing where the ground is loaded"). The server world only.
//
// Nothing is hooked until a travel asks to wait, and with nobody waiting the hook reads nothing of the game.
#include <windows.h>

#include <atomic>
#include <cstddef>
#include <cstring>

#include "game_functions/items.g.h"
#include "game_functions/world.g.h"
#include "rider_pairs.h"
#include "services/kiln_queries.h"
#include "wait_core.h"
#include "world_internal.h"

namespace kw {
namespace {

namespace gf = kiln::gate::functions;
using HoldTap = gf::world::teleportLanding::tap_hold;

constexpr const char* kRow = "world.teleport_wait";
constexpr int kPlaceTries = 40;  // a checked hook is refused while a thread stands in its bytes: tried again each tick
constexpr double kFixed = 4294967296.0;  // kiln-game-value: not a game value: positions are 32.32 fixed point

wait::Holds g_holds;
std::atomic<bool> g_in{false}, g_off{false}, g_wanted{false};
bool g_resolved = false;  // set once at on_ready
uintptr_t g_next = 0;     // world/TeleportApplyNext
int64_t g_component_at = -1, g_x_at = -1, g_z_at = -1;
const char* g_why = "not resolved yet";
int g_tries = 0;  // tick thread
std::atomic<uint32_t> g_waited{0}, g_timed_out{0};

double wait_now_ms() { return static_cast<double>(GetTickCount64()); }

const KilnQueriesApi* queries() {
    if (!g_api->service) return nullptr;
    const auto* t = static_cast<const KilnQueriesApi*>(g_api->service(kstr(KILN_QUERIES_SERVICE), KILN_QUERIES_VERSION));
    return t && t->header.size >= offsetof(KilnQueriesApi, coverage) + sizeof t->coverage && t->coverage ? t : nullptr;
}

bool usable() {
    return g_resolved && !g_off.load(std::memory_order_acquire) && queries() &&
           g_api->feature(kstr("qualified/queries.collider_residency"));
}

void report() {
    travel_report_row(kRow, usable(), g_off.load(), "a travel lands only once its destination is loaded",
                      g_resolved ? "kiln.queries cannot tell whether an area is loaded on this game build" : g_why);
}

void off(const char* why, unsigned long code) {
    if (g_off.exchange(true)) return;
    if (code)
        KW_E("world.teleport_wait: %s (exception 0x%08lx); off until the server restarts", why, code);
    else
        KW_E("world.teleport_wait: %s; off until the server restarts", why);
    g_holds.clear();
    report();
}

struct Seen {
    HoldTap::ModifyEvent* ev;
};

void hold_body(void* c) {
    HoldTap::ModifyEvent& ev = *static_cast<Seen*>(c)->ev;
    const bool rules = travel_grants_have(KILN_TRAVEL_WAIT_FOR_GROUND);
    if (!g_holds.any() && !rules) return;  // nobody waits: nothing of the game is read
    void* program = ev.programCtx;
    if (!program || travel_world_kind(program) != 0) return;  // kiln-game-value: sigdb storage.kind: 0 is the server world
    KilnEntity entity = 0;
    (void)gf::world::currentEntityId::call(g_owner, program, &entity);
    if (!entity || pairs::is_rider(entity)) return;  // a rider's moves are the rider recovery's
    uint8_t* component = nullptr;
    const auto* stack = static_cast<const uint8_t*>(ev.stack);
    int64_t x = 0, y = 0, z = 0;
    if (!seh_copy(&component, static_cast<const uint8_t*>(ev.frameBase) + g_component_at, sizeof component) || !component ||
        !seh_copy(&x, stack + g_x_at, sizeof x) || !seh_copy(&y, stack + g_x_at + sizeof x, sizeof y) ||
        !seh_copy(&z, stack + g_z_at, sizeof z))
        return;
    const wait::Spot spot{static_cast<double>(x) / kFixed, static_cast<double>(y) / kFixed, static_cast<double>(z) / kFixed};
    // the player's own rules hold the game's travels; a teleport Kiln pushed waits only when it asked to
    const bool rule = rules && (travel_grants_of(entity) & KILN_TRAVEL_WAIT_FOR_GROUND) && !teleport_pushed(entity);
    switch (g_holds.at_apply(entity, spot, rule, wait_now_ms())) {
        case wait::Verdict::Pass: return;
        case wait::Verdict::Abandon: {
            // the wait ran out: the game's next look finds the teleport applied and removes it without moving anybody
            const uint8_t applied = 1;
            if (!seh_copy(component + L.tp_applied, &applied, sizeof applied)) return;
            break;
        }
        case wait::Verdict::Skip: break;
    }
    ev.nextIp = static_cast<uint64_t>(g_next);
}

void on_hold(HoldTap::ModifyEvent& ev) {
    if (g_off.load(std::memory_order_relaxed)) return;
    Seen s{&ev};
    unsigned long code = 0;
    if (!seh_call(&hold_body, &s, &code)) off("the landing wait's hook faulted", code);
}

// The game still has a teleport of this entity to apply.
bool pending_teleport(uint32_t entity) {
    uint32_t size = 0;
    const auto* tp = static_cast<const uint8_t*>(component(entity, component_hash("Teleport"), &size));
    uint8_t applied = 1;
    return tp && L.tp_applied >= 0 && static_cast<uint32_t>(L.tp_applied) < size &&
           seh_copy(&applied, tp + L.tp_applied, sizeof applied) && !applied;
}

bool loaded(const KilnQueriesApi* q, const wait::Spot& s) {
    const KilnVec3 lo{s.x - 1, s.y - 1, s.z - 1}, hi{s.x + 1, s.y + 1, s.z + 1};
    KilnQueryCoverage c{};
    c.size = sizeof c;
    return q->coverage(0, &lo, &hi, &c) == KILN_OK && c.resident;
}

}  // namespace

// ---- for teleport.cpp, cast.cpp and travel.cpp (world_internal.h) ------------------------------------------------------

void wait_resolve() {
    int64_t v = -1;
    const auto cst = [&](const char* n) { return g_api->constant(kstr(n), &v) == KILN_OK ? v : -1; };
    g_component_at = cst("world/teleport_wait.component");
    g_x_at = cst("world/teleport_wait.x");
    g_z_at = cst("world/teleport_wait.z");
}

void wait_ready() {
    // gate: raw-function world/TeleportApplyNext is no function: only where the hold tap's nextIp sends the step
    const bool symbol = g_api->symbol(kstr("world/TeleportApplyNext"), &g_next) == KILN_OK && g_next;
    g_resolved = g_api->feature(kstr(kRow)) && HoldTap::is_resolved() && symbol && g_component_at >= 0 && g_x_at >= 0 &&
                 g_z_at >= 0 && L.tp_applied >= 0 && gf::items::jobStorage::is_resolved() &&
                 gf::world::currentEntityId::is_resolved();
    if (!g_resolved) g_why = "world.teleport_wait did not resolve on this game build";
    report();
    KW_I("world.teleport_wait: %s (nothing hooked until a travel asks to wait)",
         g_resolved ? "found" : g_why);
}

uint32_t wait_parts() { return usable() ? static_cast<uint32_t>(KILN_WORLD_TRAVEL_WAIT) : 0u; }

void wait_want() {
    if (usable()) g_wanted.store(true, std::memory_order_release);
}

bool wait_place() {
    if (g_in.load(std::memory_order_acquire)) return usable();
    if (!usable()) return false;
    auto sub = HoldTap::modify(g_owner, &on_hold, 0, 0, "world/TeleportApplyHold");
    if (sub) {
        sub.detach();
        g_in.store(true, std::memory_order_release);
        KW_I("world.teleport_wait: the teleport apply system is hooked (the first travel that waits)");
        return true;
    }
    if (++g_tries >= kPlaceTries) off("the landing wait's hook did not go in (see kiln.log)", 0);
    return false;
}

bool wait_arm(KilnEntity entity, wait::Source source, uint32_t wait_ms, bool land_anyway, double arm_ms) {
    return wait_place() && g_holds.arm(entity, source, wait_ms, land_anyway, arm_ms, wait_now_ms());
}
void wait_disarm(KilnEntity entity, wait::Source source) { g_holds.disarm(entity, source); }
void wait_forget(KilnEntity entity, wait::Source source) { g_holds.forget(entity, source); }
bool wait_holding(KilnEntity entity) { return g_holds.any() && g_holds.holding(entity); }
bool wait_stayed(KilnEntity entity) {
    wait::State s{};
    return g_holds.any() && g_holds.state(entity, &s) && s == wait::State::Stay;
}

void wait_pre() {
    if (g_wanted.load(std::memory_order_acquire) && !g_in.load(std::memory_order_acquire)) wait_place();
    if (!g_holds.any()) return;
    const KilnQueriesApi* q = queries();
    g_holds.step(wait_now_ms(), [](uint32_t entity) { return pending_teleport(entity); },
                 [q](const wait::Spot& s) { return q && loaded(q, s); });
}

void wait_world_stopping() { g_holds.clear(); }

}  // namespace kw
