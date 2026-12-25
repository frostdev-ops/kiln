// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.world.travel casts: a travel request written into one player's pass of the player system
// and taken out again before the pass leaves that player; at the landing the game's own Teleport component gets the
// cast's target or is marked applied)
// kiln.world.travel's casts (native/core/abi/services/kiln_world_travel.h, since 1.0): a player does the game's own travel
// action toward a place a mod chose, and every travel, the game's own too, is reported. Which casts run and how each ends
// is cast_core.h (host-tested); here it meets the game: the sigdb feature world.travel_casts
// (sigdb/symbols/server.d/world-travel.json) and keen::ecs::TeleporterType by name. Making a character travel by writing
// the request into the player system's input was shown by Embervale Teleport and Town Portals (Greeneye0, MIT);
// docs/re/world.md "The travel action".
//
// Nothing is hooked, looked at or run per step until somebody casts or watches.
#include <windows.h>

#include <atomic>
#include <chrono>
#include <cmath>
#include <cstring>
#include <mutex>
#include <string>
#include <vector>

#include "cast_core.h"
#include "game_functions/items.g.h"
#include "game_functions/world.g.h"
#include "kiln_game_enum.hpp"
#include "rider_pairs.h"
#include "services/kiln_combat.h"
#include "transform_layout.h"
#include "travel_core.h"
#include "world_internal.h"
#include "wraps.h"  // game_in_slice

namespace kw {
namespace {

namespace gf = kiln::gate::functions;
using AskTap = gf::world::travelCasts::tap_ask;
using StartedTap = gf::world::travelCasts::tap_started;
using EndTap = gf::world::travelCasts::tap_passEnd;

constexpr const char* kRow = "world.travel_casts";
constexpr int kPlaceTries = 40;  // a checked hook is refused while a thread stands in its bytes: tried again each tick

std::mutex g_mu;  // the book and the watchers
cast::Book g_book;
struct Watcher {
    KilnOwner owner;
    KilnTravelCastFn fn;
    void* user;
};
std::vector<Watcher> g_watchers;

// what the job threads and the ticks ask without the lock
std::atomic<bool> g_waiting{false};   // a cast waits for the player system
std::atomic<bool> g_work{false};      // the tick has casts to look at or reports to hand out
std::atomic<bool> g_watching{false};  // the game's own travels are followed
std::atomic<bool> g_wanted{false};    // somebody cast or watched: the hooks belong in

std::atomic<bool> g_ok{false}, g_off{false}, g_hooks_in{false};
const char* g_why = "not resolved yet";
uint8_t g_type_normal = 0;     // keen::ecs::TeleporterType.Normal
uint32_t g_teleport_size = 0;  // keen::ecs::Teleport

std::mutex g_place_mu;
bool g_end_in = false, g_started_in = false, g_ask_in = false;  // under g_place_mu
int g_tries = 0;                                                  // under g_place_mu
KilnHandle g_post = 0;                                            // tick thread

thread_local cast::Injection t_pass;  // the request this thread's pass of the player system carries

double now_ms() {
    using namespace std::chrono;
    return duration<double, std::milli>(steady_clock::now().time_since_epoch()).count();
}
bool tick_thread() { return g_api->on_tick_thread() && !game_in_slice(); }
bool casts_on() { return g_ok.load(std::memory_order_acquire) && !g_off.load(std::memory_order_acquire); }

void publish_locked() {
    g_waiting.store(g_book.has_waiting(), std::memory_order_release);
    g_work.store(!g_book.empty() || g_book.has_reports(), std::memory_order_release);
    g_watching.store(!g_watchers.empty(), std::memory_order_release);
}

void report_row() {
    travel_report_row(kRow, casts_on(), g_off.load() && g_ok.load(), "a player does the game's travel action toward a mod's target",
                      g_why);
}

void casts_off(const char* why, unsigned long code) {
    if (g_off.exchange(true, std::memory_order_acq_rel)) return;
    if (code)
        KW_E("world.travel_casts: %s (exception 0x%08lx); casts are off until the server restarts", why, code);
    else
        KW_E("world.travel_casts: %s; casts are off until the server restarts", why);
    report_row();
}

// ---- the hooks (the player system, job threads) ----------------------------------------------------------------------

// The server world's player this step is about; 0 in any other world.
uint32_t server_player(void* program) {
    if (travel_world_kind(program) != 0) return 0;  // kiln-game-value: sigdb storage.kind: its 0 is the server world
    uint32_t entity = 0;
    const auto res = gf::world::currentEntityId::call(g_owner, program, &entity);
    return res.ok() ? entity : 0;
}

struct AskCtx {
    void* program;
    uint8_t* input;
    uint8_t* control;
};
void ask_body(void* p) {
    auto& x = *static_cast<AskCtx*>(p);
    const uint32_t entity = server_player(x.program);
    if (!entity) return;
    uint64_t id = 0;
    uint32_t flags = 0;
    {
        std::lock_guard lock(g_mu);
        const cast::Cast* c = g_book.waiting(entity);
        if (!c) return;
        id = c->rec.id;
        flags = c->ask;
    }
    if (!cast::inject(x.input, x.control, entity, g_type_normal, t_pass)) return;  // the player asked for one this step
    t_pass.id = id;
    t_pass.respect = (flags & KILN_CAST_RESPECT_RULES) != 0;
}
void on_ask(const AskTap::Event& ev) {
    t_pass = {};  // whatever an earlier pass left
    if (!g_waiting.load(std::memory_order_acquire) || g_off.load(std::memory_order_relaxed)) return;
    if (!ev.input || !ev.control) return;
    AskCtx c{ev.programCtx, static_cast<uint8_t*>(ev.input), static_cast<uint8_t*>(ev.control)};
    unsigned long code = 0;
    if (!seh_call(&ask_body, &c, &code)) casts_off("the travel request's hook faulted", code);
}

struct StartedCtx {
    void* program;
    bool ours;  // a cast's request
};
void started_body(void* p) {
    const auto& x = *static_cast<StartedCtx*>(p);
    const uint32_t entity = server_player(x.program);
    if (!entity) return;
    if (travel_grants_of(entity) & KILN_TRAVEL_WAIT_FOR_GROUND) wait_travel_started(entity);
    if (x.ours) return;
    std::lock_guard lock(g_mu);
    g_book.game_started(entity, now_ms(), !g_watchers.empty());
    publish_locked();
}
void on_started(const StartedTap::Event& ev) {
    const bool ours = t_pass.id && t_pass.input == ev.input;
    if (ours) t_pass.started = true;
    // the player's own travel: it matters to a cast that runs for them, and to watchers. Any travel matters to the rule
    // that holds its landing
    if (!travel_grants_have(KILN_TRAVEL_WAIT_FOR_GROUND) &&
        (ours || (!g_work.load(std::memory_order_acquire) && !g_watching.load(std::memory_order_acquire))))
        return;
    StartedCtx c{ev.programCtx, ours};
    unsigned long code = 0;
    if (!seh_call(&started_body, &c, &code)) casts_off("the travel start's hook faulted", code);
}

void end_body(void*) {
    cast::restore(t_pass);
    std::lock_guard lock(g_mu);
    g_book.passed(t_pass.id, t_pass.started, t_pass.refusal, now_ms());
    publish_locked();
}
void on_pass_end(const EndTap::Event&) {
    if (!t_pass.id) return;
    unsigned long code = 0;
    if (!seh_call(&end_body, nullptr, &code)) casts_off("the end of the player's pass faulted", code);
    t_pass = {};
}

void KILN_CALL cast_post(const KilnTickInfo*, void*);

// Any thread; serialized. The end of the pass goes in first: no request is written without it.
bool place() {
    if (g_hooks_in.load(std::memory_order_acquire)) return true;
    std::lock_guard lock(g_place_mu);
    if (g_hooks_in.load() || !casts_on()) return g_hooks_in.load();
    auto install = [](gf::Subscription sub) {
        if (!sub) return false;
        sub.detach();
        return true;
    };
    if (!g_end_in) g_end_in = install(EndTap::observe<&on_pass_end>(g_owner, 0, 0, "world/TravelPassEnd"));
    if (g_end_in && !g_started_in) g_started_in = install(StartedTap::observe<&on_started>(g_owner, 0, 0, "world/TravelStarted"));
    const bool gate = g_started_in && travel_gate_place();
    if (gate && !g_ask_in) g_ask_in = install(AskTap::observe<&on_ask>(g_owner, 0, 0, "world/TravelAsk"));
    if (g_ask_in) {
        g_hooks_in.store(true, std::memory_order_release);
        KW_I("world.travel_casts: the player system is hooked (the first cast or watcher)");
    } else if (++g_tries >= kPlaceTries) {
        casts_off("the casts' hooks did not go in (see kiln.log)", 0);
    }
    return g_hooks_in.load();
}

// ---- the tick thread ------------------------------------------------------------------------------------------------

const KilnCombatApi* combat() {
    if (!g_api->service) return nullptr;
    const auto* t = static_cast<const KilnCombatApi*>(
        g_api->service(KilnStr{KILN_COMBAT_SERVICE, sizeof(KILN_COMBAT_SERVICE) - 1}, KILN_COMBAT_VERSION));
    return t && t->header.size >= offsetof(KilnCombatApi, health) + sizeof(void*) && t->health ? t : nullptr;
}

// The player's Teleport component, when the game has not applied it yet.
uint8_t* open_teleport(uint32_t player) {
    uint32_t size = 0;
    auto* tp = static_cast<uint8_t*>(const_cast<void*>(component(player, component_hash("Teleport"), &size)));
    uint8_t applied = 1;
    if (!tp || size != g_teleport_size || !seh_copy(&applied, tp + L.tp_applied, sizeof applied) || applied) return nullptr;
    return teleport_pushed(player) ? nullptr : tp;  // Kiln's own teleport is not a cast's landing
}

cast::Seen look(uint32_t player, const KilnCombatApi* health) {
    cast::Seen s;
    s.exists = exists(player);
    if (!s.exists) return s;
    uint32_t size = 0;
    s.dead = (travel_actor_state(player) & travel_dead_bit()) != 0;
    s.rider = pairs::is_rider(player);
    s.teleport = open_teleport(player) != nullptr;
    s.held = wait_holding(player);
    s.not_loaded = wait_stayed(player);
    const auto* count = static_cast<const uint8_t*>(component(player, component_hash("TeleportCount"), &size));
    if (count && size) seh_copy(&s.count, count, sizeof s.count);
    s.has_position = position(player, &s.position) == KILN_OK;
    if (health) {
        KilnHealth h{};
        h.size = sizeof h;
        if (health->health(player, &h) == KILN_OK) s.health = h.current;
    }
    return s;
}

// Where the game is about to move the player.
bool landing_target(uint32_t player, KilnVec3* out) {
    const uint8_t* tp = open_teleport(player);
    int64_t at[3]{};
    uint32_t entity = 0;
    if (!tp) return false;
    for (int i = 0; i < 3; ++i)
        if (!seh_copy(&at[i], tp + g_teleport_source.position[i], sizeof at[i])) return false;
    if (!at[0] && !at[1] && !at[2] && seh_copy(&entity, tp + L.tp_target_entity, sizeof entity) && entity)
        return position(entity, out) == KILN_OK;
    *out = KilnVec3{fixed_to_m(at[0]), fixed_to_m(at[1]), fixed_to_m(at[2])};
    return true;
}

struct ApplyCtx {
    uint8_t* tp;
    cast::Landing landing;
};
void apply_body(void* p) {
    auto& x = *static_cast<ApplyCtx*>(p);
    const cast::Landing& l = x.landing;
    if (l.cancel) {
        x.tp[L.tp_applied] = 1;  // the game removes the component without moving anybody
        return;
    }
    const int64_t at[3] = {m_to_fixed(l.target.x), m_to_fixed(l.target.y), m_to_fixed(l.target.z)};
    for (int i = 0; i < 3; ++i) std::memcpy(x.tp + g_teleport_source.position[i], &at[i], sizeof at[i]);
    const uint32_t nobody = 0;
    std::memcpy(x.tp + L.tp_target_entity, &nobody, sizeof nobody);  // the position is the target, not an entity's pad
    if (l.own) x.tp[L.tp_find_ground] = l.find_ground ? 1 : 0;       // a redirected travel of the game keeps its search
    if (l.face) {
        const double half = l.yaw * 3.14159265358979323846 / 360.0;
        const float quat[4] = {0.0f, static_cast<float>(std::sin(half)), 0.0f, static_cast<float>(std::cos(half))};
        std::memcpy(x.tp + g_teleport_source.rotation, quat, sizeof quat);
    }
}
void apply(uint32_t player, const cast::Landing& l) {
    if (!l.cancel && !l.move) return;
    ApplyCtx c{open_teleport(player), l};
    unsigned long code = 0;
    if (c.tp && !seh_call(&apply_body, &c, &code)) casts_off("writing the cast's landing faulted", code);
}

struct Report {
    KilnTravelCastFn fn;
    void* user;
    const KilnTravelCast* cast;
};
void report_body(void* p) {
    auto& r = *static_cast<Report*>(p);
    r.fn(r.cast, r.user);
}

// Hands the reports to every watcher, with no lock held: a watcher may call back into the table.
void flush() {
    std::vector<KilnTravelCast> reports, unexplained;
    std::vector<Watcher> watchers;
    {
        std::lock_guard lock(g_mu);
        unexplained = g_book.unexplained();
    }
    for (KilnTravelCast& r : unexplained) r.refusal = travel_busy_refusal(travel_actor_state(r.player));
    {
        std::lock_guard lock(g_mu);
        for (const KilnTravelCast& r : unexplained) g_book.explain(r.id, r.refusal);
        reports = g_book.take_reports();
        if (!reports.empty()) watchers = g_watchers;
        // a cast that is over takes back its arm, unless another cast of that player is the one that armed
        for (const KilnTravelCast& r : reports)
            if ((r.state == KILN_CAST_ARRIVED || r.state == KILN_CAST_CANCELED) && !g_book.running(r.player))
                wait_disarm(r.player, wait::Source::Cast);
        publish_locked();
    }
    for (const KilnTravelCast& r : reports)
        for (const Watcher& w : watchers) {
            Report call{w.fn, w.user, &r};
            unsigned long code = 0;
            if (!seh_call(&report_body, &call, &code))
                KW_E("world.travel_casts: a cast watcher faulted (0x%08lx)", code);
        }
}

// Server tick thread, the world's jobs idle: what became of each cast, and the landing of the ones that got there.
void tick() {
    if (!g_work.load(std::memory_order_acquire)) return;
    struct Running {
        uint64_t id;
        uint32_t player;
    };
    std::vector<Running> running, landing;
    {
        std::lock_guard lock(g_mu);
        for (const uint64_t id : g_book.ids())
            if (const cast::Cast* c = g_book.find(id)) running.push_back({id, c->rec.player});
    }
    const KilnCombatApi* health = running.empty() ? nullptr : combat();
    for (const Running& r : running) {
        const cast::Seen seen = look(r.player, health);
        cast::Landing again;
        {
            std::lock_guard lock(g_mu);
            if (g_book.observe(r.id, seen, now_ms())) {
                landing.push_back(r);
            } else if (seen.held && seen.teleport) {
                // held at the landing: a cancel or another target still counts, until the game moves them
                again = g_book.landing(r.id);
            }
        }
        apply(r.player, again);
    }
    flush();
    for (const Running& r : landing) {
        KilnVec3 game{};
        const bool known = landing_target(r.player, &game);
        {
            std::lock_guard lock(g_mu);
            g_book.announce_landing(r.id, known ? &game : nullptr);
        }
        flush();  // the watchers' last word on the target
        cast::Landing out;
        {
            std::lock_guard lock(g_mu);
            if (const cast::Cast* c = g_book.running(r.player)) out = g_book.landing(c->rec.id);
        }
        apply(r.player, out);
    }
}

void KILN_CALL cast_post(const KilnTickInfo*, void*) { tick(); }

// The tick right after the step is the one that sees a landing before the game acts on it.
void subscribe_post() {
    if (g_post || !g_api->subscribe_tick) return;
    if (g_api->subscribe_tick(g_owner, KILN_TICK_POST, &cast_post, nullptr, &g_post) != KILN_OK) g_post = 0;
}

bool usable_target(const KilnVec3& t) {
    return std::isfinite(t.x) && std::isfinite(t.y) && std::isfinite(t.z) && t.x >= -1000 && t.x <= 12000 &&
           t.z >= -1000 && t.z <= 12000 && t.y >= -1000 && t.y <= 5000;
}

}  // namespace

// ---- travel.cpp's gate ----------------------------------------------------------------------------------------------

bool cast_in_pass() { return t_pass.id != 0; }

void cast_at_gate(uint8_t* answer) {
    if (!t_pass.id) return;
    if (t_pass.respect)
        t_pass.refusal = travel::refusals(*answer, 0, {});
    else
        *answer = 0;  // a mod's cast starts wherever the game's travel check would say no
}

// ---- the table (travel.cpp's) ---------------------------------------------------------------------------------------

KilnResult KILN_CALL cast_request(KilnOwner owner, const KilnTravelCastRequest* req, uint64_t* out) {
    if (out) *out = 0;
    constexpr uint32_t kFlags = KILN_CAST_REPLACE | KILN_CAST_RESPECT_RULES | KILN_CAST_FIND_GROUND | KILN_CAST_FACE_YAW |
                                KILN_CAST_WAIT_FOR_GROUND | KILN_CAST_LAND_ANYWAY;
    if (!req || !out || req->size < sizeof(KilnTravelCastRequest) || !req->player || (req->flags & ~kFlags) ||
        !usable_target(req->target) || ((req->flags & KILN_CAST_FACE_YAW) && !std::isfinite(req->yaw_deg)) ||
        ((req->flags & KILN_CAST_LAND_ANYWAY) && !(req->flags & KILN_CAST_WAIT_FOR_GROUND)))
        return KILN_ERR_INVALID_ARGUMENT;
    const bool wait_first = (req->flags & KILN_CAST_WAIT_FOR_GROUND) != 0;
    if (wait_first && !wait_parts()) return KILN_ERR_UNAVAILABLE;
    if (!casts_on()) return KILN_ERR_UNAVAILABLE;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_world.load() || !exists(req->player)) return KILN_ERR_UNAVAILABLE;
    if (pairs::is_rider(req->player)) return KILN_ERR_INVALID_ARGUMENT;
    g_wanted.store(true, std::memory_order_release);
    subscribe_post();
    place();  // tried again each tick while a hook is refused; a cast that waits too long ends REFUSED
    if (wait_first) {
        wait_want();
        wait_place();  // as above: the action takes seconds, and the hook is tried again each tick
        if (!wait_parts()) return KILN_ERR_UNAVAILABLE;
    }
    std::lock_guard lock(g_mu);
    const KilnResult rc = g_book.ask(owner, *req, now_ms(), out);
    if (rc == KILN_OK) {
        // the arm lasts as long as the game may take to come with its Teleport
        if (!wait_first) {
            wait_disarm(req->player, wait::Source::Cast);  // a replaced cast's
        } else if (!wait_arm(req->player, wait::Source::Cast, req->wait_ms, (req->flags & KILN_CAST_LAND_ANYWAY) != 0,
                             cast::kAskedLimitMs + cast::kCastLimitMs + 2000.0)) {
            (void)g_book.cancel(*out);
            *out = 0;  // no cast, and none of the player's own in the way
            publish_locked();
            return KILN_ERR_UNAVAILABLE;
        }
    }
    publish_locked();
    return rc;
}

KilnResult KILN_CALL cast_read(uint64_t id, KilnTravelCast* out) {
    if (!out || out->size < sizeof(KilnTravelCast)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    return g_book.read(id, out) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL cast_of(KilnEntity player, KilnTravelCast* out) {
    if (!player || !out || out->size < sizeof(KilnTravelCast)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    const cast::Cast* c = g_book.running(player);
    if (!c) return KILN_ERR_NOT_FOUND;
    *out = c->rec;
    return KILN_OK;
}

KilnResult KILN_CALL cast_set_target(uint64_t id, const KilnVec3* target) {
    if (!target || !usable_target(*target)) return KILN_ERR_INVALID_ARGUMENT;
    if (!casts_on()) return KILN_ERR_UNAVAILABLE;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    std::lock_guard lock(g_mu);
    return g_book.set_target(id, *target);
}

KilnResult KILN_CALL cast_cancel(uint64_t id) {
    if (!casts_on()) return KILN_ERR_UNAVAILABLE;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    std::lock_guard lock(g_mu);
    const KilnResult rc = g_book.cancel(id);
    publish_locked();
    return rc;
}

KilnResult KILN_CALL cast_watch(KilnOwner owner, KilnTravelCastFn fn, void* user) {
    if (fn && !casts_on()) return KILN_ERR_UNAVAILABLE;
    if (fn && !tick_thread()) return KILN_ERR_WRONG_THREAD;
    {
        std::lock_guard lock(g_mu);
        std::erase_if(g_watchers, [&](const Watcher& w) { return w.owner == owner; });
        if (fn) g_watchers.push_back({owner, fn, user});
        publish_locked();
    }
    if (fn) {
        g_wanted.store(true, std::memory_order_release);
        subscribe_post();
        place();
    }
    return KILN_OK;
}

// ---- boot and world (travel.cpp) ------------------------------------------------------------------------------------

// on_ready: whether casts work on this build. `gate` and `mask`: travel.cpp's place in the player system is there.
void cast_ready(bool gate) {
    using namespace kiln::game_enum;
    // kiln-game-value: kiln.types keen::ecs::TeleporterType.Normal: what a travel to a normal teleporter carries
    const int64_t normal = value(types(g_api), "keen::ecs::TeleporterType", "Normal");
    const uint64_t component_size = type_size(types(g_api), "keen::ecs::Teleport");
    const bool feature = g_api->feature(kstr(kRow));
    const bool sites = AskTap::is_resolved() && StartedTap::is_resolved() && EndTap::is_resolved() &&
                       gf::world::currentEntityId::is_resolved() && gf::items::jobStorage::is_resolved();
    if (normal < 0 || normal > 255)
        g_why = "this build's keen::ecs::TeleporterType names are unknown (kiln.types)";
    else if (!feature || !sites || !gate)
        g_why = "world.travel_casts did not resolve on this game build";
    else if (!teleport_init() || L.tp_applied < 0 || L.tp_find_ground < 0 || L.tp_target_entity < 0 ||
             component_size <= static_cast<uint64_t>(L.tp_find_ground) || !travel_dead_bit())
        g_why = "the game's Teleport component is not known on this build (kiln.world teleport)";
    else {
        g_teleport_size = static_cast<uint32_t>(component_size);
        g_type_normal = static_cast<uint8_t>(normal);
        g_ok.store(true, std::memory_order_release);
    }
    report_row();
    KW_I("world.travel_casts: %s (nothing hooked until a cast or a watcher)", casts_on() ? "on" : g_why);
}

uint32_t cast_parts() { return casts_on() ? static_cast<uint32_t>(KILN_WORLD_TRAVEL_CAST) : 0; }

void cast_follow() {
    if (!casts_on()) return;
    g_wanted.store(true, std::memory_order_release);
    place();
}

// Server Pre: a hook the game would not take last tick, and the casts' deadlines.
void cast_pre() {
    if (g_wanted.load(std::memory_order_acquire)) place();
    tick();
}

void cast_world_stopping() {
    {
        std::lock_guard lock(g_mu);
        g_book.stop_world();
        publish_locked();
    }
    flush();
}

void cast_owner_retiring(KilnOwner owner) {
    std::lock_guard lock(g_mu);
    std::erase_if(g_watchers, [&](const Watcher& w) { return w.owner == owner; });
    g_book.drop_owner(owner);
    publish_locked();
}

}  // namespace kw
