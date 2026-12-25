// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.world.travel: per-player travel grants; at the player system's travel check and its start test the answer is changed for the player it is about, in that call's own frame; nothing else is written)
// kiln.world.travel (native/core/abi/services/kiln_world_travel.h, since 1.0): when a player may travel. The grants and
// what they do to the game's answer are travel_core.h (host-tested); here they meet the game: the sigdb features
// world.travel_rules and world.travel_rules.glide (sigdb/symbols/server.d/world-travel.json), players.travelRefusal and
// keen::actor::StateFlag by name. Where the game judges a travel request, and which refusals to lift there, were shown by
// Air Time, Deshrouded and Embervale Teleport (Greeneye0, MIT); docs/re/world.md "When travel is allowed".
//
// Nothing is hooked until somebody grants something (set, set_local) or casts; check() only reads and calls the game's
// check. The table also carries the casts (cast.cpp), which share the gate's hook.
#include <windows.h>

#include <atomic>
#include <bit>
#include <cstring>
#include <mutex>
#include <string>

#include "game_functions/combat.g.h"
#include "game_functions/items.g.h"
#include "game_functions/players.g.h"
#include "game_functions/world.g.h"
#include "kiln_game_enum.hpp"
#include "rider_pairs.h"
#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"
#include "travel_core.h"
#include "world_internal.h"
#include "wraps.h"  // game_in_slice

namespace kw {
namespace {

namespace gf = kiln::gate::functions;
using GateTap = gf::world::travelChecks::tap_gate;
using StartTap = gf::world::travelChecks::tap_stateTest;

constexpr uint32_t kGrant = KILN_WORLD_TRAVEL_GRANT, kGlide = KILN_WORLD_TRAVEL_GRANT_GLIDE,
                   kCheck = KILN_WORLD_TRAVEL_CHECK;
// the grants that change the game's travel check; KILN_TRAVEL_WAIT_FOR_GROUND is the landing wait's (wait.cpp)
constexpr uint32_t kCheckGrants = KILN_TRAVEL_ALL_GRANTS & ~static_cast<uint32_t>(KILN_TRAVEL_WAIT_FOR_GROUND);
constexpr const char* kRow = "world.travel_rules";
constexpr const char* kGlideRow = "world.travel_rules.glide";
constexpr int kPlaceTries = 40;  // a checked hook is refused while a thread stands in its bytes: tried again each tick

travel::Grants g_grants;
travel::StateBits g_bits;
thread_local travel::LastAnswer g_last;

std::atomic<uint32_t> g_parts{0};
std::atomic<uint32_t> g_off{0};  // parts off for the process (a fault, a hook that did not go in)
const char* g_why_grant = "not resolved yet";
const char* g_why_glide = "not resolved yet";
int64_t g_mask_at = -1, g_actor_at = -1, g_storage_kind = -1;
uint64_t g_fog_at = 0;

std::mutex g_place_mu;
std::atomic<bool> g_grant_in{false}, g_glide_in{false}, g_gate_in{false};
bool g_answer_in = false;  // under g_place_mu
int g_grant_tries = 0, g_glide_tries = 0;

bool feature(const char* n) { return g_api->feature(KilnStr{n, std::strlen(n)}); }
int64_t cst(const char* n) {
    int64_t v = -1;
    return g_api->constant(KilnStr{n, std::strlen(n)}, &v) == KILN_OK ? v : -1;
}
bool tick_thread() { return g_api->on_tick_thread() && !game_in_slice(); }
uint32_t parts_now() { return g_parts.load(std::memory_order_acquire) & ~g_off.load(std::memory_order_acquire); }

void report_rows() {
    auto row = [](const char* name, uint32_t part, const char* what, const char* why) {
        travel_report_row(name, (parts_now() & part) != 0, (g_off.load() & g_parts.load() & part) != 0, what, why);
    };
    row(kRow, kGrant, "a player's travel rules out of the Shroud, while falling and under water", g_why_grant);
    row(kGlideRow, kGlide, "a player's travel rules while gliding", g_why_glide);
}

void part_off(uint32_t part, const char* why, unsigned long code) {
    if (g_off.fetch_or(part, std::memory_order_acq_rel) & part) return;
    if (code)
        KW_E("world.travel_rules: %s (exception 0x%08lx); that part is off until the server restarts", why, code);
    else
        KW_E("world.travel_rules: %s; that part is off until the server restarts", why);
    report_rows();
}

// ---- the hooks ------------------------------------------------------------------------------------------------------

// -1: not readable. 0: the server world.
int world_kind_of(void* ctx) {
    void* job = ctx ? *static_cast<void**>(ctx) : nullptr;
    if (!job) return -1;
    const auto res = gf::items::jobStorage::call(g_owner, job);
    return res.ok() && res.value ? static_cast<const uint8_t*>(res.value)[g_storage_kind] : -1;
}

// The grants of the player one step of the player system is about: the entity's in the server world (none while seated on
// a creature), the local player's in a client's prediction world.
uint32_t grants_for(void* ctx) {
    const int kind = world_kind_of(ctx);
    if (kind < 0) return 0;
    if (kind != 0) return g_grants.local();  // kiln-game-value: sigdb storage.kind: its 0 is the server world
    uint32_t entity = 0;
    const auto res = gf::world::currentEntityId::call(g_owner, ctx, &entity);
    return res.ok() ? travel::on_foot(g_grants, entity, pairs::is_rider(entity)) : 0;
}

bool actor_has(void* actor, uint64_t bit) {
    if (!bit) return false;
    const auto res = gf::combat::actorStateTest::call(g_owner, actor, static_cast<uint8_t>(std::countr_zero(bit)));
    return res.ok() && res.value;
}

void answer_body(void* c) {
    auto& ev = *static_cast<gf::players::travelRefusal::AfterEvent*>(c);
    auto* out = static_cast<uint8_t*>(ev.maskOut);
    if (out) *out = travel::answer_for_local(*out, g_grants.local(), ev.state, g_bits, g_last);
}
void on_answer(gf::players::travelRefusal::AfterEvent& ev) {
    if (g_off.load(std::memory_order_relaxed) & kGrant) return;
    unsigned long code = 0;
    if (!seh_call(&answer_body, &ev, &code)) part_off(kGrant, "the travel check's hook faulted", code);
}

struct GateCtx {
    void* program;
    uint8_t* frame;
};
void gate_body(void* c) {
    auto& x = *static_cast<GateCtx*>(c);
    uint8_t* answer = x.frame + g_mask_at;
    if (g_last.fresh) *answer = travel::answer_for_player(*answer, grants_for(x.program), g_bits, g_last);
    cast_at_gate(answer);  // after the player's rules: what a cast that keeps them is refused for
}
void on_gate(const GateTap::Event& ev) {
    // only right after a call of the check on this thread, or with a cast's request in this pass
    if ((!g_last.fresh && !cast_in_pass()) || !ev.frameBase || (g_off.load(std::memory_order_relaxed) & kGrant)) return;
    GateCtx c{ev.programCtx, static_cast<uint8_t*>(ev.frameBase)};
    unsigned long code = 0;
    if (!seh_call(&gate_body, &c, &code)) part_off(kGrant, "the player system's travel hook faulted", code);
}

struct StartCtx {
    void* program;
    uint8_t* frame;
    bool may;
};
void start_body(void* c) {
    auto& x = *static_cast<StartCtx*>(c);
    const uint32_t grants = grants_for(x.program);
    if (!(grants & (KILN_TRAVEL_WHILE_FALLING | KILN_TRAVEL_WHILE_GLIDING))) return;
    void* actor = *reinterpret_cast<void**>(x.frame + g_actor_at);
    if (!actor) return;
    const uint64_t state = (actor_has(actor, g_bits.falling) ? g_bits.falling : 0) |
                           (actor_has(actor, g_bits.gliding) ? g_bits.gliding : 0);
    x.may = travel::may_start(grants, state, g_bits);
}
void on_start(StartTap::ModifyEvent& ev) {
    // the game's own yes stays
    if (ev.mayStart || !ev.frameBase || !g_grants.any(kCheckGrants) || (g_off.load(std::memory_order_relaxed) & kGlide)) return;
    StartCtx c{ev.programCtx, static_cast<uint8_t*>(ev.frameBase), false};
    unsigned long code = 0;
    if (!seh_call(&start_body, &c, &code)) part_off(kGlide, "the travel start hook faulted", code);
    else if (c.may) ev.mayStart = 1;
}

bool install(gf::Subscription sub) {
    if (!sub) return false;
    sub.detach();
    return true;
}

// Under g_place_mu.
bool gate_in() {
    if (!g_gate_in.load() && install(GateTap::observe<&on_gate>(g_owner, 0, 0, "world/TravelGateRet")))
        g_gate_in.store(true, std::memory_order_release);
    return g_gate_in.load();
}

// Hooks go in once somebody grants something, and stay. Any thread; serialized.
void place() {
    if (!g_grants.any(kCheckGrants)) return;
    const uint32_t have = parts_now();
    if (((have & kGrant) == 0 || g_grant_in.load(std::memory_order_acquire)) &&
        ((have & kGlide) == 0 || g_glide_in.load(std::memory_order_acquire)))
        return;
    std::lock_guard lock(g_place_mu);
    if ((have & kGrant) && !g_grant_in.load()) {
        // the check's hook first: the player system's place does nothing until it has seen an answer
        if (!g_answer_in)
            g_answer_in = install(gf::players::travelRefusal::after(g_owner, &on_answer, 0, 0, "players/TravelRefusal"));
        if (g_answer_in && gate_in()) {
            g_grant_in.store(true, std::memory_order_release);
            KW_I("world.travel_rules: the travel check is hooked (the first travel rule)");
        } else if (++g_grant_tries >= kPlaceTries) {
            part_off(kGrant, "the travel check's hooks did not go in (see kiln.log)", 0);
        }
    }
    if ((have & kGlide) && !g_glide_in.load()) {
        if (install(StartTap::modify<&on_start>(g_owner, 0, 0, "world/TravelStateTest"))) {
            g_glide_in.store(true, std::memory_order_release);
            KW_I("world.travel_rules.glide: the travel start test is hooked");
        } else if (++g_glide_tries >= kPlaceTries) {
            part_off(kGlide, "the travel start test's hook did not go in (see kiln.log)", 0);
        }
    }
}

// ---- the table ------------------------------------------------------------------------------------------------------

uint32_t KILN_CALL t_parts() { return parts_now() | cast_parts() | wait_parts(); }

KilnResult refuse_unsupported(uint32_t grants) {
    if (grants & ~static_cast<uint32_t>(KILN_TRAVEL_ALL_GRANTS)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t have = parts_now();
    if ((grants & KILN_TRAVEL_WHILE_GLIDING) && !(have & kGlide)) return KILN_ERR_UNAVAILABLE;
    if ((grants & kCheckGrants) && !(have & kGrant)) return KILN_ERR_UNAVAILABLE;
    // the rule holds only a travel the player started, and the casts' hooks are what tells it
    if ((grants & KILN_TRAVEL_WAIT_FOR_GROUND) && (!wait_parts() || !cast_parts())) return KILN_ERR_UNAVAILABLE;
    return KILN_OK;
}

KilnResult KILN_CALL t_set(KilnOwner owner, KilnEntity player, uint32_t grants) {
    if (!player) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (const KilnResult r = refuse_unsupported(grants); r != KILN_OK) return r;
    if (!g_grants.set(owner, player, grants)) return KILN_ERR_UNAVAILABLE;  // the table is full
    place();
    if (grants & KILN_TRAVEL_WAIT_FOR_GROUND) {
        wait_want();
        wait_place();
        cast_follow();
    }
    return KILN_OK;
}

KilnResult KILN_CALL t_set_local(KilnOwner owner, uint32_t grants) {
    // a client's own map and prediction have nothing to wait for: the server lands its players
    grants &= ~static_cast<uint32_t>(KILN_TRAVEL_WAIT_FOR_GROUND);
    if (const KilnResult r = refuse_unsupported(grants); r != KILN_OK) return r;
    g_grants.set_local(owner, grants);
    place();
    return KILN_OK;
}

KilnResult KILN_CALL t_check(KilnEntity player, KilnWorldTravelCheck* out) {
    if (!out || out->size < sizeof(KilnWorldTravelCheck) || !player) return KILN_ERR_INVALID_ARGUMENT;
    if (!(parts_now() & kCheck)) return KILN_ERR_UNAVAILABLE;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    *out = KilnWorldTravelCheck{sizeof(KilnWorldTravelCheck), 0, 0, 0, 0, 0};
    uint32_t actor_size = 0, sensor_size = 0;
    void* actor = const_cast<void*>(component(player, component_hash("Actor"), &actor_size));
    const auto* sensor = static_cast<const uint8_t*>(component(player, component_hash("EnvironmentSensor"), &sensor_size));
    int8_t fog = 0;
    if (!actor || !sensor || g_fog_at >= sensor_size || !seh_copy(&fog, sensor + g_fog_at, sizeof fog)) return KILN_OK;
    uint64_t state = 0;
    for (const uint64_t bit : {g_bits.falling, g_bits.gliding, g_bits.water, g_bits.dead, g_bits.safe_zone})
        if (actor_has(actor, bit)) state |= bit;
    uint8_t answer = 0;
    // the game's own, without any hook on it: the grants are applied below
    if (!gf::players::travelRefusal::call_unhooked(g_owner, &answer, fog, state).ok()) return KILN_OK;
    out->mounted = pairs::is_rider(player) ? 1 : 0;
    out->grants = travel::on_foot(g_grants, player, out->mounted != 0);
    out->game_refused = travel::refusals(answer, state, g_bits);
    out->refused = travel::with_grants(out->game_refused, out->grants, state, g_bits);
    out->known = 1;
    return KILN_OK;
}

const KilnWorldTravelApi kTravelTable = {
    {sizeof(KilnWorldTravelApi), KILN_WORLD_TRAVEL_VERSION}, &t_parts, &t_set, &t_set_local, &t_check,
    &cast_request, &cast_read, &cast_of, &cast_set_target, &cast_cancel, &cast_watch};

void KILN_CALL travel_owner_retiring(KilnOwner owner, void*) {
    g_grants.drop_owner(owner);
    cast_owner_retiring(owner);
    teleport_owner_retiring(owner);
}

}  // namespace

// ---- shared with cast.cpp -------------------------------------------------------------------------------------------

void travel_report_row(const char* name, bool on, bool faulted, const char* what, const char* why) {
    if (!g_api->service) return;
    const auto* caps = static_cast<const KilnCapsApi*>(
        g_api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, KILN_CAPS_VERSION));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(void*) || !caps->report) return;
    const std::string text = on ? std::string(what) : std::string(faulted ? "its hook faulted or did not go in (kiln.log)" : why);
    caps->report(g_owner, KilnStr{name, std::strlen(name)}, on ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                 on ? KILN_CAP_REASON_NONE : faulted ? KILN_CAP_REASON_FAULTED : KILN_CAP_REASON_SYMBOL_MISSING,
                 KilnStr{text.data(), text.size()});
}

int travel_world_kind(void* program_ctx) { return world_kind_of(program_ctx); }

uint64_t travel_dead_bit() { return g_bits.dead; }
uint64_t travel_actor_state(uint32_t entity) {
    uint32_t size = 0;
    const auto* actor = static_cast<const uint8_t*>(component(entity, component_hash("Actor"), &size));
    uint64_t state = 0;
    return F.dead && actor && size >= static_cast<uint32_t>(L.actor_state) + sizeof state &&
                   seh_copy(&state, actor + L.actor_state, sizeof state)
               ? state
               : 0;
}
uint32_t travel_busy_refusal(uint64_t state) { return travel::busy_refusal(state, g_bits); }

uint32_t travel_grants_of(uint32_t entity) { return g_grants.of(entity); }
bool travel_grants_have(uint32_t mask) { return g_grants.any(mask); }

bool travel_gate_place() {
    if (g_gate_in.load(std::memory_order_acquire)) return true;
    std::lock_guard lock(g_place_mu);
    return gate_in();
}

// ---- boot (world.cpp) -------------------------------------------------------------------------------------------------

void travel_resolve() {
    g_mask_at = cst("world/travel.mask");
    g_actor_at = cst("world/travel.actor");
    g_storage_kind = cst("storage.kind");
    wait_resolve();
    if (g_api->service) {
        const auto* hooks = static_cast<const KilnHooksApi*>(
            g_api->service(KilnStr{KILN_HOOKS_SERVICE, sizeof(KILN_HOOKS_SERVICE) - 1}, KILN_HOOKS_VERSION));
        KilnHandle h = 0;
        if (!hooks || hooks->header.size < offsetof(KilnHooksApi, unsubscribe_owner_retiring) + sizeof(void*) ||
            !hooks->subscribe_owner_retiring || hooks->subscribe_owner_retiring(g_owner, &travel_owner_retiring, nullptr, &h) != KILN_OK)
            KW_W("world.travel_rules: no owner-retiring observer here; an owner's grants end when it takes them back or the world stops");
    }
}

// on_ready: the state names, the sensor's field, which parts work.
void travel_ready() {
    using namespace kiln::game_enum;
    const KilnTypesApi* t = types(g_api);
    constexpr const char* kState = "keen::actor::StateFlag";
    g_bits = {bit(t, kState, "Falling", 64), bit(t, kState, "HangGliding", 64), bit(t, kState, "UnderWater", 64),
              bit(t, kState, "Dead", 64), bit(t, kState, "InSaveZone", 64)};
    uint32_t fog_size = 0;
    // kiln-game-value: kiln.types keen::ecs::EnvironmentSensor.fogType: one byte, what the player system hands the check
    const bool fog = field(t, "keen::ecs::EnvironmentSensor", "fogType", &g_fog_at, &fog_size) && fog_size == 1;
    const bool named = g_bits.falling && g_bits.gliding && g_bits.water && g_bits.dead && g_bits.safe_zone;
    const bool check = named && fog && gf::players::travelRefusal::is_resolved() && gf::combat::actorStateTest::is_resolved();
    uint32_t parts = check ? kCheck : 0;

    if (!named) g_why_grant = "this build's keen::actor::StateFlag names are unknown (kiln.types)";
    else if (!feature(kRow) || !GateTap::is_resolved() || !gf::players::travelRefusal::is_resolved() ||
             !gf::items::jobStorage::is_resolved() || !gf::world::currentEntityId::is_resolved() || g_mask_at < 0 ||
             g_storage_kind < 0)
        g_why_grant = "world.travel_rules did not resolve on this game build";
    else parts |= kGrant;

    if (!(parts & kGrant)) g_why_glide = g_why_grant;
    else if (!feature(kGlideRow) || !StartTap::is_resolved() || !gf::combat::actorStateTest::is_resolved() || g_actor_at < 0)
        g_why_glide = "world.travel_rules.glide did not resolve on this game build";
    else parts |= kGlide;

    g_parts.store(parts, std::memory_order_release);
    report_rows();
    wait_ready();
    cast_ready((parts & kGrant) != 0);
    KW_I("world.travel_rules: %s, gliding %s, check %s (nothing hooked until a travel rule asks)",
         parts & kGrant ? "on" : g_why_grant, parts & kGlide ? "on" : g_why_glide, parts & kCheck ? "on" : "off");
}

void travel_pre() { place(); }  // server and client Pre: a hook the game would not take last tick

void travel_world_event(const KilnWorldEvent* event) {
    if (!event || event->kind != KILN_WORLD_SERVER || event->event != KILN_WORLD_STOPPING) return;
    g_grants.drop_world();
    cast_world_stopping();
    wait_world_stopping();
}

KilnResult travel_register(const KilnApi* api, KilnOwner owner) {
    return api->register_service(owner, KilnStr{KILN_WORLD_TRAVEL_SERVICE, sizeof(KILN_WORLD_TRAVEL_SERVICE) - 1}, &kTravelTable);
}

}  // namespace kw
