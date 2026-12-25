// SPDX-License-Identifier: MIT
// gate: binder playerState (what playerState's holds inside the game's step compose is applied here)
// gate: raw-function players/ControlRowFirst and players/ControlRowMore are places inside a program, not functions: two mid hooks
// Where each field of step_holds.h is applied in the game's own step, hooked only while some player has a range on it,
// and the link a joined client gets its own ranges through. Everything on the hooks runs on the game's job workers, for
// each player: no allocation, no lock that waits, no C# call. The root motion scale uses kiln.world's program wraps
// instead of a hook.
//
// The places for stamina and mana (between two of the game's reads of them), velocity (around the game's movement step)
// and the outside-world countdown (at the game's zone tick) are Greeneye0's Air Time's; the pending fall fraction is the
// one Air Time and Embervale Teleport clear. MIT, Copyright (c) 2026 Greeneye0.
#include "step_holds_game.h"

#include <windows.h>

#include <algorithm>
#include <atomic>
#include <climits>
#include <cmath>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string_view>
#include <utility>

#include "game_functions/combat.g.h"
#include "game_functions/creatureFlight.g.h"
#include "game_functions/items.g.h"
#include "game_functions/players.g.h"
#include "game_functions/world.g.h"
#include "kiln_hook.hpp"
#include "services/kiln_client.h"
#include "services/kiln_combat.h"
#include "services/kiln_types.h"
#include "services/kiln_world.h"
#include "step_holds_link.h"

namespace kiln::stepholds::game {
namespace {

namespace gf = kiln::gate::functions;

static_assert(kSlots == KILN_PLAYER_STEP_SLOTS);
constexpr const char* kProgram = "player_control_action_sequence";

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnWorldApi* g_world = nullptr;
const KilnClientApi* g_client = nullptr;
const KilnCombatApi* g_combat = nullptr;
Holds g_holds;
uint32_t g_fields = 0;

// sigdb constants (both game builds); what a place needs is read only when its field bit is set
int64_t g_ctx_job = -1, g_slice_storage = -1, g_storage_kind = -1, g_world_storage = -1;
int64_t g_row = 0, g_row_size = 0, g_actor_slot = -1;  // player_control_action_sequence's iterator, from rbp
int64_t g_velocity = -1;                                // locomotion's row: the velocity slot
int64_t g_find_info = -1, g_info_slot = -1;             // AttrFind's result: the definition; the definition: its slot
// keen::ecs::AttributeComponent, by the types' own names
uint64_t g_root_at = 0, g_storage_at = 0, g_flags_at = 0, g_count_at = 0;
int64_t g_zone_state = -1, g_zone_countdown = -1, g_zone_flags = -1, g_zone_bit = 0;
int64_t g_fall_frame = 0, g_fall_pct = -1;
// component offsets by the types' own names, for reading back
uint64_t g_velocity_at = 0, g_countdown_at = 0, g_pending_at = 0;
uint32_t g_velocity_hash = 0, g_state_hash = 0, g_damage_hash = 0, g_graph_hash = 0;
// ServerAnimationGraphInput's animationInputs.rootMotionConfig.scaleConfig: enabled and scaleMod
uint64_t g_enabled_at = 0, g_scale_at = 0, g_scale_end = 0;

// one view of the control program per world kind; a new world makes a new one, the old one stays for jobs that hold it
struct Layout {
    KilnForeignLayout view{};
    uint64_t session = 0;
    int32_t stamina = -1, mana = -1, registry = -1;
};
std::atomic<const Layout*> g_layout[KILN_WORLD_KINDS]{};
uint64_t g_tried[KILN_WORLD_KINDS] = {UINT64_MAX, UINT64_MAX, UINT64_MAX};
std::atomic<uint32_t> g_stamina_id{0}, g_stamina_max{0}, g_mana_id{0}, g_mana_max{0};

MidHook2 g_row_first, g_row_more;
gf::Subscription g_motion_before, g_motion_after, g_zone, g_fall;

KilnStr str(const char* s) { return {s, std::strlen(s)}; }
void log(int32_t level, const char* line) { g_api->log(g_owner, level, str(line)); }

template <class T> T read(const void* p) {
    T value;
    std::memcpy(&value, p, sizeof value);
    return value;
}
template <class T> T read(uintptr_t p) { return read<T>(reinterpret_cast<const void*>(p)); }

// The player entity whose row this program context is at, in the server world or this game's prediction of its own player
bool player_row(uintptr_t ctx, KilnEntity* entity, uint32_t* kind_out) {
    if (!ctx) return false;
    const auto job = read<uintptr_t>(ctx + g_ctx_job);
    const auto* storage = job ? read<const uint8_t*>(job + g_slice_storage) : nullptr;
    if (!storage) return false;
    const uint32_t kind = storage[g_storage_kind];
    if (kind > KILN_WORLD_PREDICTION) return false;
    KilnSessionInfo session{};
    session.size = sizeof session;
    if (g_api->session(&session) != KILN_OK || !session.worlds[kind] ||
        reinterpret_cast<uintptr_t>(storage) != session.worlds[kind] + g_world_storage)
        return false;
    uint32_t id = 0;
    const auto current = gf::world::currentEntityId::call(g_owner, reinterpret_cast<void*>(ctx), &id);
    if (!current.ok() || !current.value || !id || id > kPlayers) return false;
    if (kind != KILN_WORLD_SERVER) {
        KilnClientState client{};
        client.size = sizeof client;
        if (!g_client || g_client->state(&client) != KILN_OK || client.local_player != id) return false;
    }
    *entity = id;
    if (kind_out) *kind_out = kind;
    return true;
}

// ---- stamina and mana -----------------------------------------------------------------------------------------------
// The game's current and maximum attribute values, found as the game's own network_stamina_attribute finds them (Air
// Time). The root id and the slot are checked, so a component that is not this attribute's is left alone.
bool attribute(const uint8_t* data, void* registry, uint32_t id, int32_t* out) {
    alignas(16) uint8_t result[32]{};
    if (!gf::items::attrFind::call(g_owner, result, id, registry).ok()) return false;
    const auto* def = read<const uint8_t*>(result + g_find_info);
    if (result[0] || !def || read<uint32_t>(def) != read<uint32_t>(data + g_root_at)) return false;
    const uint32_t slot = read<uint16_t>(def + g_info_slot);
    if (slot >= data[g_count_at]) return false;
    const uint32_t offset = read<uint16_t>(data + g_storage_at) + 4u * slot;
    if (offset < 8 || offset > 36) return false;
    *out = read<int32_t>(data + offset);
    return true;
}
void hold_attribute(void** slot, void* registry, const Range& range, uint32_t id, uint32_t max_id) {
    const auto* data = static_cast<const uint8_t*>(*slot);
    if (!data || !registry || !(data[g_flags_at] & 1) || !id || !max_id) return;  // flags bit 0: initialised
    int32_t current = 0, maximum = 0;
    if (!attribute(data, registry, id, &current) || !attribute(data, registry, max_id, &maximum) || current < 0) return;
    const int32_t want = attribute_value(current, maximum, range);
    if (want == current) return;
    const auto component = gf::players::writeAttributes::call(g_owner, slot);  // marks it written
    if (component.ok() && component.value) gf::combat::attrAdd::call(g_owner, component.value, registry, want - current, id);
}
// player_control_action_sequence, after its iterator yielded a row (al): rbx ProgramContext, rbp + row the iterator
void on_row(KilnRegisters& r) {
    if (!(r.rax & 0xff) || !g_holds.active()) return;
    KilnEntity e = 0;
    uint32_t kind = 0;
    if (!player_row(r.rbx, &e, &kind)) return;
    Range stamina, mana;
    const bool has_stamina = g_holds.get(e, kStamina, &stamina), has_mana = g_holds.get(e, kMana, &mana);
    if (!has_stamina && !has_mana) return;
    const Layout* l = g_layout[kind].load(std::memory_order_acquire);
    if (!l) return;
    auto* row = reinterpret_cast<uint64_t*>(r.rbp + g_row);
    if (row[0] != r.rbx || g_world->foreign_check(&l->view, row, nullptr) != KILN_OK) return;
    auto* registry = reinterpret_cast<void*>(row[l->registry]);
    if (has_stamina)
        hold_attribute(reinterpret_cast<void**>(row + l->stamina), registry, stamina, g_stamina_id.load(std::memory_order_relaxed),
                       g_stamina_max.load(std::memory_order_relaxed));
    if (has_mana)
        hold_attribute(reinterpret_cast<void**>(row + l->mana), registry, mana, g_mana_id.load(std::memory_order_relaxed),
                       g_mana_max.load(std::memory_order_relaxed));
}

// ---- velocity -------------------------------------------------------------------------------------------------------
// Before and after the game's movement step of a row (players run it too): the step starts from the held velocity and
// leaves it
void hold_velocity(void* row_ptr) {
    if (!row_ptr || !g_holds.active()) return;
    auto* row = static_cast<uint8_t*>(row_ptr);
    KilnEntity e = 0;
    if (!player_row(read<uintptr_t>(row), &e, nullptr)) return;
    const auto* now = read<const float*>(row + g_velocity);
    if (!now) return;
    float want[3];
    bool change = false;
    for (uint32_t i = 0; i < 3; ++i) {
        want[i] = now[i];
        Range range;
        if (std::isnan(want[i]) || !g_holds.get(e, kVelocityX + i, &range)) continue;
        want[i] = static_cast<float>(clamp(range, now[i]));
        change = change || want[i] != now[i];
    }
    if (!change) return;
    const auto written = gf::creatureFlight::writeVelocity::call(g_owner, reinterpret_cast<void*>(row + g_velocity));
    if (written.ok() && written.value) std::memcpy(written.value, want, sizeof want);
}

// ---- the outside-world countdown ------------------------------------------------------------------------------------
// Before the zone tick counts down: a player already outside counts from the held value, so a minimum keeps them from
// being taken back. The step on which they cross the bounds is the game's own.
void hold_countdown(void* row_ptr) {
    if (!row_ptr || !g_holds.active()) return;
    auto* row = static_cast<uint8_t*>(row_ptr);
    KilnEntity e = 0;
    if (!player_row(read<uintptr_t>(row), &e, nullptr)) return;
    Range range;
    if (!g_holds.get(e, kOutsideCountdown, &range)) return;
    // the row's slot for PlayerState: the engine's iterator record of six words (data, three chunk words, index and tag,
    // change tracker), as world/wraps.cpp game_slice_mark reads it
    const auto* rec = reinterpret_cast<const uint64_t*>(row + g_zone_state);
    auto* state = reinterpret_cast<uint8_t*>(rec[0]);
    if (!state || !(read<uint32_t>(state + g_zone_flags) & static_cast<uint32_t>(g_zone_bit))) return;
    const double seconds = static_cast<double>(read<int64_t>(state + g_zone_countdown)) / 1e9;
    const double want = clamp(range, seconds);
    if (want == seconds) return;
    const int64_t ns = want >= 9.2e9 ? INT64_MAX : want <= -9.2e9 ? INT64_MIN : static_cast<int64_t>(want * 1e9);
    if (rec[5])  // marked written, as the game marks it
        gf::world::markWritten::call(g_owner, reinterpret_cast<void*>(rec[5]), reinterpret_cast<void*>(rec[1]),
                                     reinterpret_cast<void*>(rec[2]), reinterpret_cast<void*>(rec[3]),
                                     static_cast<uint16_t>(rec[4]), static_cast<uint8_t>(rec[4] >> 16));
    std::memcpy(state + g_zone_countdown, &ns, sizeof ns);
}

// ---- pending fall damage --------------------------------------------------------------------------------------------
// fall_damage_infliction reads the fraction a fall is about to take (after kiln.combat's own handler): one already taken
// is negative, which is also what a maximum of 0 leaves
void on_fall(const gf::combat::fallDamageInfliction::tap_fallCheck::Event& ev) {
    if (!g_holds.active()) return;
    KilnEntity e = 0;
    if (!player_row(reinterpret_cast<uintptr_t>(ev.programCtx), &e, nullptr)) return;
    Range range;
    if (!g_holds.get(e, kPendingFallDamage, &range)) return;
    auto* block = read<uint8_t*>(reinterpret_cast<uintptr_t>(ev.frameBase) + g_fall_frame);
    if (!block) return;
    const float pending = read<float>(block + g_fall_pct);
    if (!(pending > 0)) return;
    float want = static_cast<float>(clamp(range, pending));
    if (want == pending) return;
    if (!(want > 0)) want = -pending;
    std::memcpy(block + g_fall_pct, &want, sizeof want);
}

// ---- root motion scale ----------------------------------------------------------------------------------------------
// An animation that carries the body does it in the graph step, by its inputs' rootMotionConfig.scaleConfig: what the
// game's RootMotionScaleModifierEvent sets. The step multiplies the animation's movement by it, along the character's own
// axes, whenever `enabled` is set (docs/re/npc-internals.md 2.2). Two programs read that component (sigdb/programs),
// behind the last one that writes it: the graph step, and the copy every client gets. They can run at the same time, so
// the held number is put there right after the writer and the game's own goes back when both are done. Each step ends
// with the game's number in place, in the server world and in a game's prediction of its own player alike, so the two
// agree about it, and a released hold leaves nothing behind. The component has no change tracker
// (creatures/anim_state.cpp): nothing to mark.
struct Animation;
struct Stage {
    const char* program;
    bool lends;  // else: one of the readers
    Animation* in = nullptr;
    KilnHandle wrap = 0;
    int32_t list = -1, slot = -1;  // ServerAnimationGraphInput in the program's descriptor
};
struct Animation {
    explicit Animation(uint32_t world) : kind(world) {
        for (Stage& s : stages) s.in = this;
    }
    const uint32_t kind;  // KILN_WORLD_SERVER, KILN_WORLD_PREDICTION
    // the one that lends goes in last: never without the two that give back
    Stage stages[ScaleLoans::kReaders + 1] = {{"server_update_animation_graph_2", false},
                                              {"server_to_network_animation_graph_input", false},
                                              {"locomotion_animation", true}};
    ScaleLoans loans;
    bool failed = false;
};
Animation g_animation[2] = {Animation(KILN_WORLD_SERVER), Animation(KILN_WORLD_PREDICTION)};
std::mutex g_animation_mu;  // stages and failed: the server's tick thread and a client's main thread. Never held for Holds' lock

struct StageRun {
    KilnGameSlice* slice;
    const Stage* stage;
};

// What is held on entity e in a run of that world kind; false: nothing
bool held_scale(uint32_t kind, KilnEntity e, Range (&range)[3], ScaleHolds* holds) {
    bool any = false;
    for (uint32_t i = 0; i < 3; ++i) {
        const bool held = g_holds.get(e, kRootMotionScaleX + i, &range[i]);
        (*holds)[i] = held ? &range[i] : nullptr;
        any = any || held;
    }
    if (!any || kind == KILN_WORLD_SERVER) return any;
    KilnClientState client{};  // a prediction runs this game's own player only
    client.size = sizeof client;
    return g_client && g_client->state(&client) == KILN_OK && client.local_player == e;
}

uint8_t* graph_input(const StageRun& run, const uint64_t* iter) {
    uint32_t size = 0;
    uint8_t writable = 0;  // the readers declare it read-only: the last of them puts back what was there before both
    auto* data = static_cast<uint8_t*>(g_world->game_slice_slot(run.slice, iter, run.stage->list, run.stage->slot, &size, &writable));
    return data && (!size || size >= g_scale_end) ? data : nullptr;
}
MotionScale scale_in(const uint8_t* component) {
    MotionScale s;
    s.enabled = component[g_enabled_at];
    std::memcpy(s.value.data(), component + g_scale_at, sizeof s.value);
    return s;
}
void scale_to(uint8_t* component, const MotionScale& s) {
    std::memcpy(component + g_scale_at, s.value.data(), sizeof s.value);
    component[g_enabled_at] = s.enabled;
}

uint32_t KILN_CALL lend_scale(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    const auto& run = *static_cast<const StageRun*>(user);
    ScaleLoans& loans = run.stage->in->loans;
    if (!ScaleLoans::bit(e)) return 0;
    Range range[3];
    ScaleHolds holds{};
    const bool held = g_holds.wants(kAnimation) && held_scale(run.stage->in->kind, e, range, &holds);
    if (!held && !(loans.out() & ScaleLoans::bit(e))) return 0;
    if (!held) holds = {};
    uint8_t* data = graph_input(run, iter);
    MotionScale put;
    if (data && loans.lend(e, scale_in(data), holds, &put)) scale_to(data, put);
    return 0;
}
uint32_t KILN_CALL scale_read(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    const auto& run = *static_cast<const StageRun*>(user);
    ScaleLoans& loans = run.stage->in->loans;
    if (!(loans.out() & ScaleLoans::bit(e))) return 0;
    uint8_t* data = graph_input(run, iter);
    MotionScale put;
    if (data && loans.read(e, scale_in(data), &put)) scale_to(data, put);
    return 0;
}

// The players in a slice, bit (entity - 1); most slices are creatures
uint32_t players_in(const KilnGameSlice& slice) {
    if (!slice.entity_ids || slice.entity_stride < 4) return ~0u;  // not told: look at each row
    const auto* ids = reinterpret_cast<const uint8_t*>(slice.entity_ids);
    uint32_t mask = 0;
    for (uint32_t i = 0; i < slice.count; ++i) mask |= ScaleLoans::bit(read<uint32_t>(ids + static_cast<size_t>(i) * slice.entity_stride));
    return mask;
}

// After each of the three programs, for every slice of theirs. With nothing held it reads two numbers and returns
void KILN_CALL on_animation(KilnGameSlice* slice, void* user) {
    const auto* stage = static_cast<const Stage*>(user);
    const uint32_t care = stage->lends && g_holds.wants(kAnimation) ? ~0u : stage->in->loans.out();
    if (!care || !slice || slice->world_kind != stage->in->kind || !slice->count || !(players_in(*slice) & care)) return;
    StageRun run{slice, stage};
    g_world->game_slice_iterate(slice, stage->lends ? &lend_scale : &scale_read, &run);
}

bool find_input(uint32_t directory, int32_t index, Stage& s) {
    for (const int32_t list : {int32_t(KILN_GAME_LIST_WRITE), int32_t(KILN_GAME_LIST_READ), int32_t(KILN_GAME_LIST_READ_OPT)}) {
        if (s.lends && list != KILN_GAME_LIST_WRITE) break;
        KilnStr names[64]{};
        const int32_t n = g_world->game_program_list(directory, index, list, names, 64);
        for (int32_t i = 0; i < n && i < 64; ++i) {
            const std::string_view name(names[i].ptr, names[i].len);
            if (name != "ServerAnimationGraphInput" && name != "keen::ecs::ServerAnimationGraphInput") continue;
            s.list = list;
            s.slot = i;
            return true;
        }
    }
    return false;
}

void animation_failed(Animation& a, const char* program, const char* why) {
    a.failed = true;
    char line[360];
    std::snprintf(line, sizeof line, "players: root motion scale holds are off %s: %s: %s",
                  a.kind == KILN_WORLD_SERVER ? "in the server world" : "in this game's prediction (the server still holds them)", program, why);
    log(KILN_LOG_WARN, line);
}

// The three stages of one world kind, as far as its programs are there already
void hook_animation(Animation& a) {
    const uint32_t directory = a.kind == KILN_WORLD_PREDICTION ? KILN_WORLD_CLIENT : a.kind;
    for (Stage& s : a.stages) {
        if (s.wrap) continue;
        const int32_t index = g_world->game_program_find(directory, str(s.program));
        if (index < 0) {
            if (g_world->game_program_find(directory, str(kProgram)) >= 0) animation_failed(a, s.program, "this game has no such program");
            return;  // else: that world's programs are not there yet
        }
        if (!find_input(directory, index, s)) return animation_failed(a, s.program, "it does not use the animation inputs on this build");
        const KilnResult rc = g_world->game_program_wrap(g_owner, a.kind, index, KILN_WRAP_AFTER, 0, &on_animation, &s, &s.wrap);
        if (rc == KILN_OK && s.wrap) continue;
        s.wrap = 0;
        char why[80];
        std::snprintf(why, sizeof why, "it could not be wrapped (%d)", static_cast<int>(rc));
        return animation_failed(a, s.program, why);
    }
}
// kiln.world refuses a stage in the next Pre at the earliest, and takes one out that faults or is too slow
void follow_animation(Animation& a) {
    constexpr const char kNoView[] = "no slot view";
    for (Stage& s : a.stages) {
        if (!s.wrap || a.failed) continue;
        KilnGameWrapInfo info{};
        info.size = sizeof info;
        const KilnResult rc = g_world->game_wrap_info(s.wrap, &info);
        info.detail[sizeof info.detail - 1] = 0;
        const bool runs = info.state == KILN_WRAP_PENDING ||
                          (info.state == KILN_WRAP_ACTIVE && info.disabled == KILN_WRAP_OK && std::strncmp(info.detail, kNoView, sizeof kNoView - 1) != 0);
        if (rc == KILN_OK ? runs : rc != KILN_ERR_NOT_FOUND) continue;
        animation_failed(a, s.program, info.detail[0] ? info.detail : "kiln.world took Kiln's stage out");
    }
}
// The tick thread, or a client's main thread, from the first hold on. The stages stay when nothing is held: a hold that
// starts later has no step to wait for. again: a hold asks anew, so what failed is tried once more. False: the place does
// not work in the server world
bool animation_works(bool again) {
    if (!(g_fields & (1u << kRootMotionScaleX))) return false;
    static uint32_t turns = 0;
    std::lock_guard lock(g_animation_mu);
    const bool look = again || ++turns % 64 == 0;
    for (Animation& a : g_animation) {
        if (a.kind == KILN_WORLD_PREDICTION && g_api->side() != KILN_SIDE_CLIENT) continue;
        if (a.failed && again) {
            for (Stage& s : a.stages)
                if (s.wrap) g_world->game_program_unwrap(std::exchange(s.wrap, KilnHandle{0}));
            a.failed = false;
        }
        if (!a.failed) hook_animation(a);
        if (look) follow_animation(a);
    }
    return !g_animation[0].failed;
}
void keep_animation() {
    if (g_holds.wants(kAnimation) && !animation_works(false)) g_holds.lost(kAnimation);
}

// ---- hooks ----------------------------------------------------------------------------------------------------------
bool hook_row(MidHook2& h, const char* name) {
    uintptr_t site = 0;
    return g_api->symbol(str(name), &site) == KILN_OK && site && h.install(g_api, g_owner, site, &on_row, name);
}
// Under Holds' lock, on the thread that changed it. A place with two hooks has both or neither
uint32_t set_places(void*, uint32_t wanted) {
    const auto want = [wanted](Place p) { return (wanted & (1u << p)) != 0; };
    if (!want(kActions)) {
        g_row_first.revoke();
        g_row_more.revoke();
    } else if (!g_row_first) {
        if (!hook_row(g_row_first, "players/ControlRowFirst") || !hook_row(g_row_more, "players/ControlRowMore")) {
            g_row_first.revoke();
            g_row_more.revoke();
            log(KILN_LOG_WARN, "players: stamina and mana holds apply between steps only: the control program could not be hooked");
        }
    }
    if (!want(kMotion)) {
        g_motion_before.reset();
        g_motion_after.reset();
    } else if (!g_motion_before.ok()) {
        g_motion_before = gf::creatureFlight::flyingStep::before(
            g_owner, [](gf::creatureFlight::flyingStep::BeforeEvent& ev) { hold_velocity(ev.row); }, 0, 0, "players/StepMotionBefore");
        g_motion_after = gf::creatureFlight::flyingStep::after(
            g_owner, [](gf::creatureFlight::flyingStep::AfterEvent& ev) { hold_velocity(ev.row); }, 0, 0, "players/StepMotionAfter");
        if (!g_motion_before.ok() || !g_motion_after.ok()) {
            g_motion_before.reset();
            g_motion_after.reset();
            log(KILN_LOG_WARN, "players: velocity holds are off: the movement step could not be hooked");
        }
    }
    if (!want(kZone)) {
        g_zone.reset();
    } else if (!g_zone.ok()) {
        g_zone = gf::players::outsideZoneTick::before(
            g_owner, [](gf::players::outsideZoneTick::BeforeEvent& ev) { hold_countdown(ev.row); }, 0, 0, "players/StepZone");
        if (!g_zone.ok()) log(KILN_LOG_WARN, "players: outside-world countdown holds are off: the zone tick could not be hooked");
    }
    if (!want(kFall)) {
        g_fall.reset();
    } else if (!g_fall.ok()) {
        // after kiln.combat's own handler (priority 0): a combat mod's decision first, the hold on the result
        g_fall = gf::combat::fallDamageInfliction::tap_fallCheck::observe<&on_fall>(g_owner, -10, 0, "players/StepFall");
        if (!g_fall.ok()) log(KILN_LOG_WARN, "players: pending fall damage holds are off: the fall check could not be hooked");
    }
    return (g_row_first && g_row_more ? 1u << kActions : 0) | (g_motion_before.ok() && g_motion_after.ok() ? 1u << kMotion : 0) |
           (g_zone.ok() ? 1u << kZone : 0) | (g_fall.ok() ? 1u << kFall : 0) |
           (want(kAnimation) && animation_works(true) ? 1u << kAnimation : 0);
}

// ---- the control program's view (tick thread, a client's main thread) ----------------------------------------------
void attribute_ids(uint32_t kind, std::atomic<uint32_t>& current, std::atomic<uint32_t>& maximum) {
    KilnAttributeIds ids{};
    ids.size = sizeof ids;
    ids.kind = kind;
    if (g_combat->attribute_ids(kind, &ids) != KILN_OK) return;
    current.store(ids.current_id, std::memory_order_relaxed);
    maximum.store(ids.max_id, std::memory_order_relaxed);
}
void ensure_layout(uint32_t kind) {
    if (!(g_fields & (1u << kStamina)) || !g_holds.wants(kActions)) return;
    attribute_ids(KILN_ATTR_STAMINA, g_stamina_id, g_stamina_max);
    attribute_ids(KILN_ATTR_MANA, g_mana_id, g_mana_max);
    const uint64_t session = g_world->game_world_session(kind);
    const Layout* have = g_layout[kind].load(std::memory_order_acquire);
    if ((have && have->session == session) || g_tried[kind] == session) return;
    if (g_world->game_program_find(kind, str(kProgram)) < 0) return;  // that world's programs are not there (yet)
    g_tried[kind] = session;
    auto* l = new Layout{};
    l->view.size = sizeof l->view;
    l->session = session;
    const KilnResult rc = g_world->foreign_layout(kind, str(kProgram), &l->view);
    int32_t actor = -1;
    if (rc == KILN_OK) {
        l->stamina = g_world->foreign_slot(&l->view, KILN_GAME_LIST_WRITE, str("Stamina"));
        l->mana = g_world->foreign_slot(&l->view, KILN_GAME_LIST_WRITE, str("Mana"));
        l->registry = g_world->foreign_slot(&l->view, KILN_GAME_LIST_SYS_READ, str("impact::AttributeRegistry"));
        actor = g_world->foreign_slot(&l->view, KILN_GAME_LIST_WRITE, str("Actor"));
    }
    // the view must be the iterator the game's code uses: its size, and Actor where the code reads it
    if (rc != KILN_OK || l->stamina < 0 || l->mana < 0 || l->registry < 0 || actor < 0 ||
        l->view.iter_size != static_cast<uint32_t>(g_row_size) ||
        (g_actor_slot >= 0 && actor * 8 != g_actor_slot - g_row)) {
        char line[256];
        std::snprintf(line, sizeof line,
                      "players: stamina and mana holds apply between steps only in this world: kiln.world's view of %s does not "
                      "fit the game's code (%d, %u bytes) %s", kProgram, static_cast<int>(rc), l->view.iter_size, l->view.why);
        log(KILN_LOG_WARN, line);
        delete l;
        g_layout[kind].store(nullptr, std::memory_order_release);
        return;
    }
    g_layout[kind].store(l, std::memory_order_release);
}

// ---- the link (step_holds_link.h) -----------------------------------------------------------------------------------
uint32_t KILN_CALL l_server_any(void) { return g_holds.server_any() ? 1u : 0u; }
uint32_t KILN_CALL l_server_ranges(KilnEntity entity, float* lo_hi) {
    if (!lo_hi) return 0;
    Range ranges[kFields];
    const uint32_t mask = g_holds.server_ranges(entity, ranges);
    for (uint32_t f = 0; f < kSlots; ++f) {
        const bool here = f < kFields && (mask & (1u << f));
        lo_hi[2 * f] = here ? ranges[f].lo : 0;
        lo_hi[2 * f + 1] = here ? ranges[f].hi : 0;
    }
    return mask;
}
void KILN_CALL l_client_set(KilnEntity entity, uint32_t mask, const float* lo_hi) {
    Range ranges[kFields];
    for (uint32_t f = 0; lo_hi && f < kFields; ++f) ranges[f] = Range{lo_hi[2 * f], lo_hi[2 * f + 1]};
    g_holds.client_set(entity, lo_hi ? mask & g_fields : 0, ranges);
    ensure_layout(KILN_WORLD_PREDICTION);
    keep_animation();
}
void KILN_CALL l_client_clear(void) { g_holds.client_clear(); }
const KilnPlayerStepLink kLink = {{sizeof(KilnPlayerStepLink), KILN_PLAYER_STEP_LINK_VERSION},
                                  &l_server_any, &l_server_ranges, &l_client_set, &l_client_clear};

// ---- what this build has --------------------------------------------------------------------------------------------
bool constant(const char* name, int64_t* out) { return g_api->constant(str(name), out) == KILN_OK; }
// a signed byte displacement, as sigdb reads it (0x80..0xFF: negative)
bool displacement(const char* name, int64_t* out) {
    if (!constant(name, out) || *out < -128 || *out > 0xff) return false;
    if (*out >= 0x80) *out -= 0x100;
    return true;
}
bool field_offset(const KilnTypesApi* types, const char* type, const char* name, uint64_t* out) {
    const KilnType* t = types->type_by_name(str(type));
    for (int depth = 0; t && depth < 4; ++depth) {
        KilnTypeInfo info{};
        info.size = sizeof info;
        if (types->type_info(t, &info) != KILN_OK) return false;
        for (uint32_t i = 0; i < info.field_count; ++i) {
            KilnTypeField field{};
            if (types->type_field(t, i, &field) == KILN_OK && field.name.ptr &&
                std::string_view(field.name.ptr, field.name.len) == name)
                return *out = field.offset, true;
        }
        t = info.inner;
    }
    return false;
}

uint32_t resolve() {
    const bool rows = g_api->feature(str("world.lifecycle")) && gf::world::currentEntityId::is_resolved() &&
                      constant("playerHolds/context.job", &g_ctx_job) && g_ctx_job >= 0 &&
                      constant("playerHolds/job.slice_storage", &g_slice_storage) && g_slice_storage >= 0 &&
                      constant("storage.kind", &g_storage_kind) && g_storage_kind >= 0 &&
                      constant("world.storage", &g_world_storage) && g_world_storage >= 0;
    if (!rows || !g_world || g_world->header.size < offsetof(KilnWorldApi, foreign_check) + sizeof(void*) || !g_world->component ||
        !g_world->component_hash || !g_world->game_world_session || !g_world->game_program_find || !g_world->foreign_layout ||
        !g_world->foreign_slot || !g_world->foreign_check)
        return 0;
    const auto* types = static_cast<const KilnTypesApi*>(g_api->service(str(KILN_TYPES_SERVICE), KILN_TYPES_VERSION));
    if (!types || !types->type_by_name || !types->type_info || !types->type_field) return 0;
    uint32_t fields = 0;
    int64_t actor = -1;
    if (constant("playerHolds/pcas.actor", &actor) && actor >= 0) g_actor_slot = actor;
    if (g_api->feature(str("players.step_holds")) && displacement("players/step.row", &g_row) &&
        constant("players/step.rowSize", &g_row_size) && g_row_size > 0 && g_row_size <= 0x4000 && g_combat &&
        g_combat->attribute_ids && gf::items::attrFind::is_resolved() && gf::combat::attrAdd::is_resolved() &&
        gf::players::writeAttributes::is_resolved() && constant("players/attr_find.info", &g_find_info) && g_find_info > 0 &&
        g_find_info <= 24 && constant("players/attr_info.slot", &g_info_slot) && g_info_slot >= 0 && g_info_slot <= 0xff &&
        field_offset(types, "keen::ecs::AttributeComponent", "rootId", &g_root_at) &&
        field_offset(types, "keen::ecs::AttributeComponent", "storageOffset", &g_storage_at) &&
        field_offset(types, "keen::ecs::AttributeComponent", "flags", &g_flags_at) &&
        field_offset(types, "keen::ecs::AttributeComponent", "storageCount", &g_count_at))
        fields |= (1u << kStamina) | (1u << kMana);
    g_velocity_hash = g_world->component_hash(str("keen::ecs::Velocity"));
    if (gf::creatureFlight::flyingStep::is_resolved() && gf::creatureFlight::writeVelocity::is_resolved() &&
        constant("creature-flight/iterator.velocity", &g_velocity) && g_velocity > 0 && g_velocity <= 0x1000 && g_velocity_hash &&
        field_offset(types, "keen::ecs::Velocity", "velocity", &g_velocity_at))
        fields |= (1u << kVelocityX) | (1u << kVelocityY) | (1u << kVelocityZ);
    g_state_hash = g_world->component_hash(str("keen::ecs::PlayerState"));
    if (g_api->feature(str("players.step_zone")) && gf::players::outsideZoneTick::is_resolved() &&
        gf::world::markWritten::is_resolved() && constant("players/outsideZone.state", &g_zone_state) && g_zone_state > 0 &&
        constant("players/outsideZone.countdown", &g_zone_countdown) && g_zone_countdown >= 0 &&
        constant("players/outsideZone.flags", &g_zone_flags) && g_zone_flags >= 0 &&
        constant("players/outsideZone.outsideBit", &g_zone_bit) && g_zone_bit > 0 && g_state_hash &&
        field_offset(types, "keen::ecs::PlayerState", "outsideSafeZoneCountdown", &g_countdown_at))
        fields |= 1u << kOutsideCountdown;
    g_damage_hash = g_world->component_hash(str("keen::ecs::DynamicFallDamage"));
    if (g_api->feature(str("combat.falls")) && gf::combat::fallDamageInfliction::tap_fallCheck::is_resolved() &&
        displacement("combat/fall.frame", &g_fall_frame) && g_fall_frame < 0 && constant("combat/fall.pct", &g_fall_pct) &&
        g_fall_pct >= 0 && g_fall_pct <= 0x100 && g_damage_hash &&
        field_offset(types, "keen::ecs::DynamicFallDamage", "detectedFallDamagePercentage", &g_pending_at))
        fields |= 1u << kPendingFallDamage;
    g_graph_hash = g_world->component_hash(str("keen::ecs::ServerAnimationGraphInput"));
    uint64_t inputs = 0, config = 0, scale = 0, enabled = 0, values = 0;
    if (g_world->header.size >= offsetof(KilnWorldApi, game_slice_slot) + sizeof(void*) && g_world->game_program_wrap &&
        g_world->game_program_unwrap && g_world->game_wrap_info && g_world->game_program_list && g_world->game_slice_iterate &&
        g_world->game_slice_slot && g_graph_hash &&
        field_offset(types, "keen::ecs::ServerAnimationGraphInput", "animationInputs", &inputs) &&
        field_offset(types, "keen::AnimationGraphInputs", "rootMotionConfig", &config) &&
        field_offset(types, "keen::RootMotionConfig", "scaleConfig", &scale) &&
        field_offset(types, "keen::RootMotionScaleConfig", "enabled", &enabled) &&
        field_offset(types, "keen::RootMotionScaleConfig", "scaleMod", &values)) {
        g_enabled_at = inputs + config + scale + enabled;
        g_scale_at = inputs + config + scale + values;
        g_scale_end = std::max<uint64_t>(g_enabled_at + 1, g_scale_at + sizeof(MotionScale::value));
        fields |= (1u << kRootMotionScaleX) | (1u << kRootMotionScaleY) | (1u << kRootMotionScaleZ);
    }
    return fields;
}

}  // namespace

void ready(const KilnApi* api, KilnOwner owner, const Env& who) {
    if (g_api) return;
    g_api = api;
    g_owner = owner;
    const auto table = [&](const char* name, uint32_t version) { return api->service(str(name), version); };
    g_world = static_cast<const KilnWorldApi*>(table(KILN_WORLD_SERVICE, KILN_WORLD_VERSION));
    g_client = static_cast<const KilnClientApi*>(table(KILN_CLIENT_SERVICE, KILN_CLIENT_VERSION));
    if (g_client && (g_client->header.size < offsetof(KilnClientApi, state) + sizeof(void*) || !g_client->state)) g_client = nullptr;
    g_combat = static_cast<const KilnCombatApi*>(table(KILN_COMBAT_SERVICE, KILN_COMBAT_VERSION));
    g_fields = resolve();
    Env env = who;
    env.places = &set_places;
    g_holds.set_env(env);
    api->register_service(owner, str(KILN_PLAYER_STEP_LINK), &kLink);
    char line[160];
    std::snprintf(line, sizeof line, "players: holds inside the game's step: fields 0x%x of 0x%x on this build", g_fields,
                  (1u << kFields) - 1);
    log(g_fields == (1u << kFields) - 1 ? KILN_LOG_INFO : KILN_LOG_WARN, line);
}

uint32_t fields() { return g_fields; }
Holds& holds() { return g_holds; }

bool arm(uint64_t a, uint64_t b, uint32_t field, const Range& range) {
    if (!g_api || !g_holds.arm(a, b, field, range)) return false;
    if (field > kMana) return true;
    ensure_layout(KILN_WORLD_SERVER);
    // this world's control program was looked at and does not fit (its warning is in the log): not in the step
    if (g_layout[KILN_WORLD_SERVER].load(std::memory_order_acquire) ||
        g_tried[KILN_WORLD_SERVER] != g_world->game_world_session(KILN_WORLD_SERVER))
        return true;
    g_holds.disarm(a, b, field);
    return false;
}

void publish() {
    if (!g_api) return;
    g_holds.publish();
    ensure_layout(KILN_WORLD_SERVER);
    ensure_layout(KILN_WORLD_PREDICTION);
    keep_animation();
}

KilnResult read(KilnEntity e, uint32_t field, double* out) {
    if (!out || field >= kFields || !(g_fields & (1u << field))) return KILN_ERR_UNAVAILABLE;
    uint32_t hash = 0;
    uint64_t at = 0;
    size_t need = sizeof(float);
    if (field >= kVelocityX && field <= kVelocityZ) {
        hash = g_velocity_hash, at = g_velocity_at + (field - kVelocityX) * sizeof(float);
    } else if (field == kOutsideCountdown) {
        hash = g_state_hash, at = g_countdown_at, need = sizeof(int64_t);
    } else if (field == kPendingFallDamage) {
        hash = g_damage_hash, at = g_pending_at;
    } else if (field >= kRootMotionScaleX && field <= kRootMotionScaleZ) {
        hash = g_graph_hash, need = g_scale_end;
    } else {
        return KILN_ERR_INVALID_ARGUMENT;
    }
    uint32_t size = 0;
    const auto* component = static_cast<const uint8_t*>(g_world->component(e, hash, &size));
    if (!component || at + need > size) return KILN_ERR_UNAVAILABLE;
    if (field >= kRootMotionScaleX && field <= kRootMotionScaleZ) {
        // the game's own number (off: 1), within what is held: what the animation step uses
        *out = g_animation[0].loans.game_number(e, scale_in(component)).axis(field - kRootMotionScaleX);
        Range range;
        if (g_holds.wants(kAnimation) && g_holds.get(e, field, &range)) *out = clamp(range, *out);
        return KILN_OK;
    }
    *out = field == kOutsideCountdown ? static_cast<double>(read<int64_t>(component + at)) / 1e9
                                      : static_cast<double>(read<float>(component + at));
    return KILN_OK;
}

}  // namespace kiln::stepholds::game
