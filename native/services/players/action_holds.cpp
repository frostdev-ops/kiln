// SPDX-License-Identifier: MIT
// gate: binder playerState (scoped action holds in the game's input producer and consumers)
// gate: raw-function checked playerHolds mid-sites use live program frames, skip targets, and slot helpers to gate and cut held actions
#include <windows.h>

#include <atomic>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string_view>

#include "../../core/src/entity_stamp.h"
#include "../../core/src/owners_internal.h"
#include "../../core/src/player_input_bits.h"
#include "action_holds.h"
#include "action_holds_link.h"
#include "action_holds_state.h"
#include "game_functions/content.g.h"
#include "game_functions/world.g.h"
#include "kiln_hook.hpp"
#include "player_input.h"
#include "services/kiln_client.h"
#include "services/kiln_labbot.h"
#include "services/kiln_player_action_holds.h"
#include "services/kiln_types.h"
#include "services/kiln_world.h"

namespace kiln::actionholds {
namespace {

static_assert(Move == KILN_PLAYER_HOLD_MOVEMENT && Glide == KILN_PLAYER_HOLD_GLIDER &&
              Dodge == KILN_PLAYER_HOLD_DODGE && Build == KILN_PLAYER_HOLD_BUILDING &&
              Attack == KILN_PLAYER_HOLD_ATTACK && Cast == KILN_PLAYER_HOLD_CAST &&
              Block == KILN_PLAYER_HOLD_BLOCK && UseItem == KILN_PLAYER_HOLD_USE_ITEM &&
              All == KILN_PLAYER_HOLD_ALL);

using SlotGetFn = void*(__fastcall*)(void* slot);
using CancelActionFn = void(__fastcall*)(void* actor_input);

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnOwnersInternalApi* g_owners = nullptr;
const KilnClientApi* g_client = nullptr;
const KilnWorldApi* g_world = nullptr;
const KilnPlayersApi* g_players = nullptr;
int64_t g_storage_kind = -1, g_world_storage = -1;
uint32_t g_installed = 0;
bool g_cut_installed = false;
const char* g_setup_reason = "player hold gates are not initialized";

MidHook2 g_frame, g_movement, g_glider;
enum BuildingProgram { Blueprint, Prop, Dismantle, Undo, BuildingPrograms };
MidHook2 g_building[BuildingPrograms];
uintptr_t g_building_next[BuildingPrograms]{};

MidHook2 g_ranged, g_consumable, g_weapon, g_special_ability, g_action_cut;
uintptr_t g_consumable_skip = 0, g_weapon_skip = 0, g_special_ability_skip = 0;
SlotGetFn g_actor_slot_get = nullptr;
SlotGetFn g_actor_input_write = nullptr;
CancelActionFn g_cancel_action = nullptr;

std::mutex g_mutex;
Holds g_holds;
std::atomic<bool> g_active{false};  // any hold or key waiting for a physical release
std::atomic<bool> g_server_active{false};
std::atomic<KilnPlayerHoldsPeer> g_peer_mask{nullptr};
std::atomic<KilnOwner> g_bridge{0};
Projection g_projection;
uint64_t g_client_link = 0;
bool g_projecting = false;
constexpr size_t kPlayers = KILN_PLAYERS_MAX_SLOTS;
std::array<Confirmation, kPlayers> g_confirmed;
struct Keys {
    PlayerKey player;
    InputRearm input;
    uint64_t last_raw = 0;
    uint8_t last_ranged = RangedWeaponIds::Unknown;
    bool block_blocked = false;
};
std::array<std::array<Keys, kPlayers>, KILN_WORLD_KINDS> g_keys;
uint32_t g_rearming = 0;

struct FrameLayout {
    size_t raw_slot = 0, consumed_slot = 0, job = 0, slice_storage = 0;
    size_t digital_input = 0, logical_states = 0;
    size_t cursor_slot = 0, building_item = 0, dismantle_method = 0;
    uint8_t no_dismantle = 0;
    uint64_t move = 0, glide = 0, dodge = 0, block = 0, edges = 0;
    uint64_t building = 0, building_primary = 0, building_context = 0;

    // 1.0 extended gates (Attack, Cast, Block, UseItem, Cut)
    size_t pcas_ctx = 0, pcas_consumed = 0, pcas_actor = 0, pcas_actor_input = 0, pcas_item_reg = 0;
    size_t actor_pb_state = 0, actor_trigger_type = 0, actor_used_item = 0;
    size_t item_slot = 0, weapon_type = 0;
    bool has_ranged_layout = false;
    bool has_item_slot = false;
    bool has_actor_layout = false;
    EquipmentSlotIds equip_ids{};
    RangedWeaponIds ranged_ids{};
    ActionTriggerIds trigger_ids{};
};
FrameLayout g_layout;

KilnStr str(const char* s) { return {s, std::strlen(s)}; }

template <class T> const T* service(const char* name, uint32_t version, size_t need) {
    const auto* table = static_cast<const T*>(g_api->service(str(name), version));
    return table && table->header.size >= need ? table : nullptr;
}

bool layout_constant(const char* name, size_t& offset) {
    int64_t value = -1;
    if (g_api->constant(str(name), &value) != KILN_OK || value < 0 || value > 8192) return false;
    offset = static_cast<size_t>(value);
    return true;
}

bool type_info(const KilnTypesApi& types, const KilnType* type, KilnTypeInfo& info) {
    info.size = sizeof info;
    return type && types.type_info(type, &info) == KILN_OK;
}

bool field(const KilnTypesApi& types, const KilnType* type, std::string_view name, KilnTypeField& found,
           KilnTypeInfo& member) {
    for (unsigned depth = 0; type && depth < 8; ++depth) {
        KilnTypeInfo info{};
        if (!type_info(types, type, info)) return false;
        for (uint32_t i = 0; info.kind == KILN_TYPE_STRUCT && i < info.field_count; ++i) {
            KilnTypeField candidate{};
            if (types.type_field(type, i, &candidate) != KILN_OK || !candidate.name.ptr ||
                std::string_view(candidate.name.ptr, candidate.name.len) != name) continue;
            if (!type_info(types, candidate.type, member) || candidate.offset > info.type_size ||
                member.type_size > info.type_size - candidate.offset) return false;
            found = candidate;
            return true;
        }
        if (info.kind != KILN_TYPE_STRUCT && info.kind != KILN_TYPE_TYPEDEF) break;
        type = info.inner;
    }
    return false;
}

bool nested_offset(const KilnTypesApi& types, const char* root, std::initializer_list<const char*> path,
                   size_t& offset, size_t bytes, const KilnType** out_type = nullptr) {
    const KilnType* cur = types.type_by_name(str(root));
    size_t total = 0;
    KilnTypeInfo last{};
    for (const char* seg : path) {
        KilnTypeField f{};
        if (!field(types, cur, seg, f, last)) return false;
        total += f.offset;
        cur = f.type;
    }
    if (last.type_size != bytes) return false;
    if (out_type) *out_type = cur;
    offset = total;
    return true;
}

bool input_offset(const KilnTypesApi& types, const char* root, const char* group, const char* name, size_t& offset,
                  size_t bytes, const KilnType** out_type = nullptr) {
    return nested_offset(types, root, {group, name}, offset, bytes, out_type);
}

bool enum_value(const KilnTypesApi& types, const KilnType* type, uint32_t count, std::string_view lookup, int64_t& value) {
    for (uint32_t i = 0; i < count; ++i) {
        KilnStr name{};
        if (types.type_enum(type, i, &name, &value) == KILN_OK && name.ptr &&
            std::string_view(name.ptr, name.len) == lookup) return true;
    }
    return false;
}

template <class Int>
bool enum_entry(const KilnTypesApi& types, const KilnType* type, uint32_t count, const char* name, Int& out) {
    int64_t v = -1;
    if (!enum_value(types, type, count, name, v) || v < 0 || v > int64_t{static_cast<Int>(~Int{0})}) return false;
    out = static_cast<Int>(v);
    return true;
}

bool bind_extended_layout(const KilnTypesApi& types, FrameLayout& layout) {
    // RangedWeapon layout (Bow / Staff / Wand state machine)
    KilnTypeField wt_field{};
    KilnTypeInfo wt_info{}, state_info{};
    const auto* state_type = types.type_by_name(str("keen::ranged_weapon::State"));
    if (field(types, types.type_by_name(str("keen::ranged_weapon::WeaponParameters")), "weaponType", wt_field, wt_info) &&
        wt_info.kind == KILN_TYPE_ENUM && wt_info.type_size == sizeof(uint8_t) &&
        type_info(types, state_type, state_info) && state_info.kind == KILN_TYPE_ENUM &&
        state_info.type_size == sizeof(uint8_t) &&
        enum_entry(types, wt_field.type, wt_info.field_count, "Bow", layout.ranged_ids.bow) &&
        enum_entry(types, wt_field.type, wt_info.field_count, "Staff", layout.ranged_ids.staff) &&
        enum_entry(types, wt_field.type, wt_info.field_count, "Wand", layout.ranged_ids.wand) &&
        enum_entry(types, state_type, state_info.field_count, "Holster", layout.ranged_ids.state_holster) &&
        enum_entry(types, state_type, state_info.field_count, "Aim", layout.ranged_ids.state_aim) &&
        enum_entry(types, state_type, state_info.field_count, "AimAndCharge", layout.ranged_ids.state_aim_and_charge) &&
        enum_entry(types, state_type, state_info.field_count, "Fire", layout.ranged_ids.state_fire) &&
        enum_entry(types, state_type, state_info.field_count, "FireEaseOut", layout.ranged_ids.state_fire_ease_out)) {
        layout.weapon_type = wt_field.offset;
        layout.has_ranged_layout = true;
    }

    // ItemInfo.equipment.slot + keen::EquipmentSlotType
    const KilnType* slot_type = nullptr;
    KilnTypeInfo slot_info{};
    if (input_offset(types, "keen::ItemInfo", "equipment", "slot", layout.item_slot, sizeof(uint8_t), &slot_type) &&
        type_info(types, slot_type, slot_info) && slot_info.kind == KILN_TYPE_ENUM &&
        slot_info.type_size == sizeof(uint8_t) &&
        enum_entry(types, slot_type, slot_info.field_count, "Invalid", layout.equip_ids.invalid) &&
        enum_entry(types, slot_type, slot_info.field_count, "MeleeWeapon", layout.equip_ids.melee_weapon) &&
        enum_entry(types, slot_type, slot_info.field_count, "Tool", layout.equip_ids.tool) &&
        enum_entry(types, slot_type, slot_info.field_count, "BuildTool", layout.equip_ids.build_tool) &&
        enum_entry(types, slot_type, slot_info.field_count, "MidRangeWeapon", layout.equip_ids.mid_range_weapon) &&
        enum_entry(types, slot_type, slot_info.field_count, "RangeWeapon", layout.equip_ids.range_weapon) &&
        enum_entry(types, slot_type, slot_info.field_count, "Spell", layout.equip_ids.spell) &&
        enum_entry(types, slot_type, slot_info.field_count, "Consumable", layout.equip_ids.consumable)) {
        layout.has_item_slot = true;
    }

    // Actor.currentAction layout (for Cut & Block LetFinish)
    const KilnType* trig_type = nullptr;
    KilnTypeInfo trig_info{};
    if (nested_offset(types, "keen::ecs::Actor", {"currentAction", "playbackContext", "state"}, layout.actor_pb_state,
                      sizeof(uint8_t)) &&
        nested_offset(types, "keen::ecs::Actor", {"currentAction", "triggerContext", "triggerType"},
                      layout.actor_trigger_type, sizeof(uint16_t), &trig_type) &&
        nested_offset(types, "keen::ecs::Actor", {"currentAction", "triggerContext", "usedItem", "itemId"},
                      layout.actor_used_item, sizeof(uint32_t)) &&
        type_info(types, trig_type, trig_info) && trig_info.kind == KILN_TYPE_ENUM &&
        trig_info.type_size == sizeof(uint16_t) &&
        enum_entry(types, trig_type, trig_info.field_count, "Primary", layout.trigger_ids.primary) &&
        enum_entry(types, trig_type, trig_info.field_count, "Primary_Tap", layout.trigger_ids.primary_tap) &&
        enum_entry(types, trig_type, trig_info.field_count, "Primary_Hold", layout.trigger_ids.primary_hold) &&
        enum_entry(types, trig_type, trig_info.field_count, "Heavy", layout.trigger_ids.heavy) &&
        enum_entry(types, trig_type, trig_info.field_count, "Secondary", layout.trigger_ids.secondary) &&
        enum_entry(types, trig_type, trig_info.field_count, "Tool", layout.trigger_ids.tool) &&
        enum_entry(types, trig_type, trig_info.field_count, "Evade", layout.trigger_ids.evade) &&
        enum_entry(types, trig_type, trig_info.field_count, "Block", layout.trigger_ids.block) &&
        enum_entry(types, trig_type, trig_info.field_count, "Parry", layout.trigger_ids.parry) &&
        enum_entry(types, trig_type, trig_info.field_count, "Glider", layout.trigger_ids.glider) &&
        enum_entry(types, trig_type, trig_info.field_count, "SpecialAbility", layout.trigger_ids.special_ability)) {
        layout.has_actor_layout = true;
    }

    return true;
}

bool bind_frame_layout(FrameLayout& layout) {
    const KilnType* logical = nullptr;
    const auto* types = service<KilnTypesApi>(KILN_TYPES_SERVICE, KILN_TYPES_VERSION,
                                             offsetof(KilnTypesApi, type_enum) + sizeof(void*));
    if (!types || !types->type_by_name || !types->type_info || !types->type_field || !types->type_enum ||
        !layout_constant("playerHolds/frame.raw_slot", layout.raw_slot) ||
        !layout_constant("playerHolds/frame.consumed_slot", layout.consumed_slot) ||
        !layout_constant("playerHolds/context.job", layout.job) ||
        !layout_constant("playerHolds/job.slice_storage", layout.slice_storage) ||
        !playerstate::input::digital_input_offset(types, layout.digital_input) ||
        !input_offset(*types, "keen::ecs::ServerConsumedPlayerInput", "inputConsumer", "logicalStates",
                      layout.logical_states, sizeof(uint64_t), &logical) || !player_input_mask(*types, logical))
        return false;

    const auto* input = types->type_by_name(str("keen::ecs::PlayerInputType"));
    KilnTypeInfo info{};
    if (!type_info(*types, input, info) || info.kind != KILN_TYPE_ENUM) return false;
    const auto bit = [&](const char* name) -> uint64_t {
        const auto index = player_input_index(*types, input, name);
        return index < 0 ? 0 : uint64_t{1} << index;
    };
    const uint64_t jump = bit("Jump");
    constexpr const char* movement[] = {"Jump", "DiveAscend", "DiveDescend", "Sprint", "Walk", "Sneak"};
    for (const char* name : movement) {
        const uint64_t value = bit(name);
        if (!value || (layout.move & value)) {
            layout.move = 0;
            break;
        }
        layout.move |= value;
    }
    layout.glide = bit("Glider");
    if (layout.glide & layout.move) {
        layout.move = 0;
        layout.glide = 0;
    }
    layout.dodge = bit("Evade");
    if (layout.dodge & (layout.move | layout.glide)) layout.dodge = 0;
    layout.block = bit("Block");
    if (layout.block & (layout.move | layout.glide | layout.dodge)) layout.block = 0;
    layout.edges = jump | layout.glide | layout.dodge | layout.block;
    KilnTypeField method{};
    KilnTypeInfo method_type{};
    int64_t none = -1;
    if (layout_constant("playerHolds/frame.cursor_slot", layout.cursor_slot) &&
        input_offset(*types, "keen::ecs::ServerCursor", "currentBuildingItemInstance", "itemId",
                     layout.building_item, sizeof(uint32_t)) &&
        field(*types, types->type_by_name(str("keen::ecs::ServerCursor")), "selectedObjectDismantleMethod", method, method_type) &&
        method_type.kind == KILN_TYPE_ENUM && method_type.type_size == sizeof(uint8_t) &&
        enum_value(*types, method.type, method_type.field_count, "None", none) && none >= 0 && none <= UINT8_MAX) {
        const uint64_t secondary = bit("SecondaryBuildingAction"), undo = bit("BuildingUndo");
        const uint64_t press = bit("MainhandAction"), tap = bit("MainhandAction_Tap");
        const uint64_t hold = bit("MainhandAction_Hold"), release = bit("MainhandAction_Release");
        const uint64_t contextual = bit("ContextualAction"), contextual_tap = bit("ContextualAction_Tap");
        const uint64_t contextual_hold = bit("ContextualAction_Hold");
        if (secondary && undo && press && tap && hold && release && contextual && contextual_tap && contextual_hold) {
            layout.dismantle_method = method.offset;
            layout.no_dismantle = static_cast<uint8_t>(none);
            layout.building = secondary | undo;
            layout.building_primary = press | tap | hold | release;
            layout.building_context = contextual | contextual_tap | contextual_hold;
            layout.edges |= layout.building | layout.building_primary | layout.building_context;
        }
    }
    bind_extended_layout(*types, layout);
    return true;
}

void refresh_active() {
    g_server_active.store(g_holds.active(), std::memory_order_release);
    g_active.store(g_holds.active() || g_projecting || g_rearming, std::memory_order_release);
}

uint64_t stamp(const KilnPlayer& player) { return entitystamp::player(player.handle, player.joined_step); }

bool current_player(KilnEntity entity, KilnPlayer& player) {
    player.size = sizeof player;
    return entity && entity <= kPlayers && g_players &&
           g_players->get(entity, &player) == KILN_OK && player.state == KILN_PLAYER_IN_GAME &&
           (player.flags & KILN_PLAYER_FROM_RECORDS);
}

struct ProgramPlayer {
    PlayerKey key;
    uint32_t kind;
};
bool program_player(uintptr_t ctx, ProgramPlayer& p) {
    if (!ctx) return false;
    const auto job = *reinterpret_cast<const uintptr_t*>(ctx + g_layout.job);
    // Use the slice's storage as kiln.world does. The Item job's secondary storage slot may be empty here.
    const auto* storage = job ? *reinterpret_cast<const uint8_t* const*>(job + g_layout.slice_storage) : nullptr;
    if (!storage) return false;
    p.kind = storage[g_storage_kind];
    if (p.kind > KILN_WORLD_PREDICTION) return false;

    KilnSessionInfo session{};
    session.size = sizeof session;
    if (g_api->session(&session) != KILN_OK || !session.worlds[p.kind] ||
        reinterpret_cast<uintptr_t>(storage) != session.worlds[p.kind] + g_world_storage)
        return false;
    const auto current = gate::functions::world::currentEntityId::call(g_owner, reinterpret_cast<void*>(ctx), &p.key.entity);
    if (!current.ok() || !current.value || !p.key.entity || p.key.entity > kPlayers) return false;

    if (p.kind != KILN_WORLD_SERVER) {
        KilnClientState client{};
        client.size = sizeof client;
        if (!g_client || g_client->state(&client) != KILN_OK || client.local_player != p.key.entity) return false;
        if (session.state != KILN_SESSION_HOST) {
            if (client.session != KILN_SESSION_REMOTE) return false;
            p.key.world = client.client_session;
            return p.key.world != 0;
        }
    }
    KilnPlayer player{};
    if (!current_player(p.key.entity, player)) return false;
    p.key.world = session.sessions[KILN_WORLD_SERVER];
    p.key.connection = stamp(player);
    return p.key.world != 0;
}

uint32_t mask(const ProgramPlayer& p) {
    return p.key.connection ? g_holds.mask(p.key) : g_projection.mask(p.key.world, p.key.entity, g_client_link);
}

uint32_t cut_mask(const ProgramPlayer& p) {
    return p.key.connection ? g_holds.cut_mask(p.key) : g_projection.cut_mask(p.key.world, p.key.entity, g_client_link);
}

template <class T> T read(uintptr_t p) {
    T value;
    std::memcpy(&value, reinterpret_cast<const void*>(p), sizeof value);
    return value;
}

uint64_t suppressed_inputs(uint32_t actions, uintptr_t cursor, bool suppress_block) {
    uint64_t result = ((actions & Move) ? g_layout.move : 0) | ((actions & Glide) ? g_layout.glide : 0) |
                      ((actions & Dodge) ? g_layout.dodge : 0) | (suppress_block ? g_layout.block : 0);
    if (!(actions & Build)) return result;
    result |= g_layout.building;
    if (!cursor) return result;
    if (read<uint32_t>(cursor + g_layout.building_item)) result |= g_layout.building_primary;
    // The same contextual inputs drive ordinary interactions when the game has no dismantle selection.
    if (read<uint8_t>(cursor + g_layout.dismantle_method) != g_layout.no_dismantle) result |= g_layout.building_context;
    return result;
}

void on_frame(KilnRegisters& r) {
    if (!g_active.load(std::memory_order_acquire)) return;
    ProgramPlayer p{};
    if (!program_player(r.rbx, p)) return;
    const auto raw = read<uintptr_t>(r.rbp + g_layout.raw_slot);
    const auto consumed = read<uintptr_t>(r.rbp + g_layout.consumed_slot);
    if (!raw || !consumed) return;
    const auto held = read<uint64_t>(raw + g_layout.digital_input);
    const auto logical = read<uint64_t>(consumed + g_layout.logical_states);

    uint64_t filtered;
    {
        std::lock_guard lock(g_mutex);
        auto& keys = g_keys[p.kind][p.key.entity - 1];
        const bool was_latched = !keys.input.empty();
        if (keys.player != p.key) keys = {p.key, {}};
        keys.last_raw = held;
        const auto actions = mask(p);
        const auto cut = cut_mask(p);
        if (!(actions & Block)) keys.block_blocked = false;
        const bool suppress_block = (cut & Block) != 0 || ((actions & Block) != 0 && keys.block_blocked);
        const auto cursor = (actions & Build) ? read<uintptr_t>(r.rbp + g_layout.cursor_slot) : 0;
        const auto suppressed = suppressed_inputs(actions, cursor, suppress_block);
        const auto passed = keys.input.filter(held, suppressed, g_layout.edges, {g_layout.building_primary, g_layout.building_context});
        const bool latched = !keys.input.empty();
        if (was_latched != latched) {
            if (latched) ++g_rearming;
            else --g_rearming;
            refresh_active();
        }
        filtered = logical & ~(suppressed | (held & ~passed));
    }
    if (filtered != logical) std::memcpy(reinterpret_cast<void*>(consumed + g_layout.logical_states), &filtered, sizeof filtered);
}

void on_movement(KilnRegisters& r) {
    if (!g_active.load(std::memory_order_acquire)) return;
    ProgramPlayer p{};
    if (!program_player(r.r13, p)) return;
    std::lock_guard lock(g_mutex);
    if (!(mask(p) & Move)) return;
    r.xmm0 = {};
    r.xmm2 = {};
}

void on_glider(KilnRegisters& r) {
    if (!g_active.load(std::memory_order_acquire)) return;
    ProgramPlayer p{};
    if (!program_player(r.rbx, p)) return;
    std::lock_guard lock(g_mutex);
    if (mask(p) & Glide) r.rcx &= ~uintptr_t{0xff};
}

void on_building(KilnRegisters& r, uintptr_t context, BuildingProgram program) {
    if (!(g_installed & Build) || !g_active.load(std::memory_order_acquire)) return;
    ProgramPlayer p{};
    if (!program_player(context, p)) return;
    std::lock_guard lock(g_mutex);
    // A stock sequence may already be running when the handle arrives. Advance the game's row iterator
    // before that sequence can edit the world or inventory.
    if (mask(p) & Build) r.rip = g_building_next[program];
}

void on_blueprint(KilnRegisters& r) { on_building(r, r.r15, Blueprint); }
void on_prop(KilnRegisters& r) { on_building(r, r.r15, Prop); }
void on_dismantle(KilnRegisters& r) { on_building(r, r.r13, Dismantle); }
void on_undo(KilnRegisters& r) { on_building(r, r.rsi, Undo); }

void on_ranged(KilnRegisters& r) {
    if (!g_active.load(std::memory_order_acquire)) return;
    if (!r.rcx || !r.rdx || !r.r8) return;
    ProgramPlayer p{};
    if (!program_player(r.r12, p)) return;
    const uint8_t state = read<uint8_t>(r.rcx);
    const uint8_t wtype = read<uint8_t>(r.r8 + g_layout.weapon_type);

    uint32_t actions = 0, cut = 0;
    {
        std::lock_guard lock(g_mutex);
        auto& keys = g_keys[p.kind][p.key.entity - 1];
        if (keys.player == p.key) keys.last_ranged = wtype;
        actions = mask(p);
        cut = cut_mask(p);
    }
    if (!(actions & (Attack | Cast))) return;
    uint8_t input[4];
    std::memcpy(input, reinterpret_cast<const void*>(r.rdx), sizeof input);
    uint8_t force_holster = static_cast<uint8_t>(r.r14 & 0xffu);
    apply_ranged_hold(state, wtype, actions, cut, g_layout.ranged_ids, input, force_holster);
    std::memcpy(reinterpret_cast<void*>(r.rdx), input, sizeof input);
    r.r14 = (r.r14 & ~uintptr_t{0xff}) | force_holster;
}

void on_consumable_start(KilnRegisters& r) {
    if (!(g_installed & UseItem) || !g_active.load(std::memory_order_acquire)) return;
    const auto ctx = read<uintptr_t>(r.rbp + g_layout.pcas_ctx);
    ProgramPlayer p{};
    if (!program_player(ctx, p)) return;
    std::lock_guard lock(g_mutex);
    if (mask(p) & UseItem) r.rip = g_consumable_skip;
}

void on_weapon_start(KilnRegisters& r) {
    if (!(g_installed & (Attack | Cast)) || !g_active.load(std::memory_order_acquire)) return;
    const auto ctx = read<uintptr_t>(r.rbp + g_layout.pcas_ctx);
    ProgramPlayer p{};
    if (!program_player(ctx, p)) return;
    const uint8_t slot = r.rsi ? read<uint8_t>(r.rsi + g_layout.item_slot) : g_layout.equip_ids.invalid;
    std::lock_guard lock(g_mutex);
    const auto& keys = g_keys[p.kind][p.key.entity - 1];
    const uint8_t last_ranged = keys.player == p.key ? keys.last_ranged : RangedWeaponIds::Unknown;
    const uint32_t act = classify_equipment_slot(slot, last_ranged, g_layout.equip_ids, g_layout.ranged_ids);
    if (act && (mask(p) & act)) r.rip = g_weapon_skip;
}

void on_special_ability(KilnRegisters& r) {
    if (!(g_installed & (Attack | Cast)) || !g_active.load(std::memory_order_acquire)) return;
    const auto ctx = read<uintptr_t>(r.rbp + g_layout.pcas_ctx);
    ProgramPlayer p{};
    if (!program_player(ctx, p)) return;
    std::lock_guard lock(g_mutex);
    // The game's special abilities are the melee classes' and the bow's: Attack. The weapon in hand is not known here,
    // and the last ranged weapon would turn a sword's special into Cast for anyone who had held a staff.
    if (mask(p) & Attack) r.rip = g_special_ability_skip;
}

void on_action_cut(KilnRegisters& r) {
    if (!g_active.load(std::memory_order_acquire)) return;
    const auto ctx = read<uintptr_t>(r.rbp + g_layout.pcas_ctx);
    ProgramPlayer p{};
    if (!program_player(ctx, p)) return;

    uint32_t actions = 0, cut = 0;
    uint8_t last_ranged = RangedWeaponIds::Unknown;
    {
        std::lock_guard lock(g_mutex);
        actions = mask(p);
        cut = cut_mask(p);
        const auto& keys = g_keys[p.kind][p.key.entity - 1];
        if (keys.player == p.key) last_ranged = keys.last_ranged;
    }
    const bool check_block_let_finish = (actions & Block) != 0 && (cut & Block) == 0 && (g_installed & Block) != 0;
    const bool check_cut = cut != 0 && g_cut_installed;
    if (!check_block_let_finish && !check_cut) return;

    const auto* actor = static_cast<const uint8_t*>(
        g_actor_slot_get(reinterpret_cast<void*>(r.rbp + g_layout.pcas_actor)));
    if (!actor) return;

    const uint8_t pb_state = read<uint8_t>(reinterpret_cast<uintptr_t>(actor) + g_layout.actor_pb_state);
    uint32_t running = 0;
    if ((pb_state & 1u) != 0) {
        const uint16_t trigger = read<uint16_t>(reinterpret_cast<uintptr_t>(actor) + g_layout.actor_trigger_type);
        uint8_t item_slot = g_layout.equip_ids.invalid;
        bool has_item = false;
        if (g_layout.has_item_slot && g_layout.pcas_item_reg && gate::functions::content::itemRegistryFind::is_resolved()) {
            const uint32_t item_id = read<uint32_t>(reinterpret_cast<uintptr_t>(actor) + g_layout.actor_used_item);
            if (item_id != 0) {
                void* item_reg = read<void*>(r.rbp + g_layout.pcas_item_reg);
                if (item_reg) {
                    const auto found = gate::functions::content::itemRegistryFind::call(g_owner, item_id, item_reg);
                    if (found.ok() && found.value) {
                        item_slot = read<uint8_t>(reinterpret_cast<uintptr_t>(found.value) + g_layout.item_slot);
                        has_item = true;
                    }
                }
            }
        }
        running = classify_running_action(trigger, item_slot, has_item, last_ranged, g_layout.trigger_ids,
                                          g_layout.equip_ids, g_layout.ranged_ids);
    }

    if (check_cut && (running & cut) != 0) {
        void* actor_input = g_actor_input_write(reinterpret_cast<void*>(r.rbp + g_layout.pcas_actor_input));
        if (actor_input) g_cancel_action(actor_input);
    }

    if (check_block_let_finish) {
        if (running == Block) {
            std::lock_guard lock(g_mutex);
            auto& keys = g_keys[p.kind][p.key.entity - 1];
            if (keys.player == p.key) keys.block_blocked = false;
        } else {
            auto* consumed = static_cast<uint8_t*>(
                g_actor_slot_get(reinterpret_cast<void*>(r.rbp + g_layout.pcas_consumed)));
            if (consumed) {
                auto logical = read<uint64_t>(reinterpret_cast<uintptr_t>(consumed) + g_layout.logical_states);
                const auto filtered = logical & ~g_layout.block;
                if (filtered != logical)
                    std::memcpy(consumed + g_layout.logical_states, &filtered, sizeof filtered);
            }
            std::lock_guard lock(g_mutex);
            auto& keys = g_keys[p.kind][p.key.entity - 1];
            if (keys.player == p.key) {
                keys.block_blocked = true;
                if (keys.last_raw & g_layout.block) {
                    const bool was_latched = !keys.input.empty();
                    keys.input.latch(g_layout.block);
                    if (!was_latched && !keys.input.empty()) {
                        ++g_rearming;
                        refresh_active();
                    }
                }
            }
        }
    }
}

void clear_keys(uint32_t kind, KilnEntity entity = 0, uint64_t connection = 0) {
    const auto clear = [connection](Keys& keys) {
        if (connection && keys.player.connection != connection) return;
        if (!keys.input.empty()) --g_rearming;
        keys = {};
    };
    if (entity) clear(g_keys[kind][entity - 1]);
    else for (auto& keys : g_keys[kind]) clear(keys);
}

void clear_client_keys() {
    clear_keys(KILN_WORLD_CLIENT);
    clear_keys(KILN_WORLD_PREDICTION);
}

// A block that a let-finish hold turned away is forgotten when holds change. The callbacks can't do it: they stop
// running with the last hold, and the next hold would drop a block the player is allowed to finish. A hold that
// stays turns a new block away again in the same step.
void unblock_keys() {
    for (auto& kind : g_keys)
        for (auto& keys : kind) keys.block_blocked = false;
}

void KILN_CALL on_world(const KilnWorldEvent* event, void*) {
    std::lock_guard lock(g_mutex);
    if (event->kind == KILN_WORLD_SERVER) {
        g_holds.clear();
        g_confirmed = {};
        clear_keys(KILN_WORLD_SERVER);
        clear_client_keys();
    } else if (event->kind == KILN_WORLD_CLIENT) {
        g_projection.clear();
        g_projecting = false;
        g_client_link = 0;
        clear_client_keys();
    } else if (event->kind == KILN_WORLD_PREDICTION) {
        clear_keys(KILN_WORLD_PREDICTION);
    }
    refresh_active();
}

void KILN_CALL on_player(const KilnPlayerEvent* event, void*) {
    const auto& player = event->player;
    if (event->kind != KILN_PLAYER_LEFT || !player.entity || player.entity > kPlayers) return;
    std::lock_guard lock(g_mutex);
    const auto connection = stamp(player);
    g_holds.remove_if([&](PlayerKey key) { return key.entity == player.entity && key.connection == connection; });
    auto& confirmation = g_confirmed[player.entity - 1];
    if (confirmation.player.connection == connection) confirmation = {};
    for (uint32_t kind = 0; kind < KILN_WORLD_KINDS; ++kind) clear_keys(kind, player.entity, connection);
    refresh_active();
}

void KILN_CALL on_owner_retiring(KilnOwner owner, void*) {
    std::lock_guard lock(g_mutex);
    if (owner == g_bridge.load(std::memory_order_relaxed)) {
        g_peer_mask.store(nullptr, std::memory_order_release);
        g_bridge.store(0, std::memory_order_release);
        g_projection.clear();
        g_projecting = false;
        g_client_link = 0;
        g_holds.clear_remote();
        g_confirmed = {};
        clear_client_keys();
    }
    g_holds.retire(owner);
    unblock_keys();
    refresh_active();
}

bool lab_bot(const KilnPlayer& player) {
    const auto* lab = service<KilnLabBotApi>(KILN_LABBOT_SERVICE, KILN_LABBOT_VERSION,
                                           offsetof(KilnLabBotApi, list) + sizeof(void*));
    if (!lab || !lab->list) return false;
    std::array<KilnLabBotInfo, kPlayers> bots{};
    for (auto& bot : bots) bot.size = sizeof bot;
    uint32_t count = 0;
    if (lab->list(bots.data(), static_cast<uint32_t>(bots.size()), &count) != KILN_OK) return false;
    for (uint32_t i = 0; i < count && i < bots.size(); ++i)
        if (bots[i].phase == KILN_LABBOT_IN_GAME && bots[i].entity == player.entity && bots[i].player == player.handle)
            return true;
    return false;
}

bool player_machine(const KilnPlayer& player, uint32_t& machine) {
    KilnPlayerSlotRaw slot{};
    slot.size = sizeof slot;
    if (!g_players->raw_slot || g_players->raw_slot(player.slot, &slot) != KILN_OK ||
        slot.state != 3 || slot.entity != player.entity || slot.handle != player.handle || slot.account_id != player.account_id)
        return false;
    machine = slot.peer;
    return true;
}

// The roster is a Pre snapshot. Check the live slot even for a host or bot that has no remote projection.
bool server_key(KilnEntity entity, uint64_t requested_stamp, PlayerKey& key, KilnPlayer& player, uint32_t& machine) {
    KilnSessionInfo session{};
    session.size = sizeof session;
    if (g_api->session(&session) != KILN_OK || !session.worlds[KILN_WORLD_SERVER] || !current_player(entity, player) ||
        stamp(player) != requested_stamp || !player_machine(player, machine))
        return false;
    key = {session.sessions[KILN_WORLD_SERVER], entity, requested_stamp};
    return key.world != 0;
}

uint32_t projected_peer_mask(KilnEntity entity, uint32_t machine) {
    const auto peer_mask = g_peer_mask.load(std::memory_order_acquire);
    return peer_mask ? peer_mask(entity, machine) : 0;
}

bool in_server_tick() {
    return g_api->on_world_thread(KILN_WORLD_SERVER) && g_world && g_world->in_program && !g_world->in_program();
}

KilnResult player_availability(KilnEntity entity, uint64_t requested_stamp, uint32_t actions,
                               PlayerKey& key, uint32_t& available, const char*& reason, bool& remote, bool& projected) {
    if (!in_server_tick())
        return KILN_ERR_WRONG_THREAD;
    if (!g_installed) { reason = g_setup_reason; return KILN_OK; }

    KilnPlayer player{};
    uint32_t machine = 0;
    if (!server_key(entity, requested_stamp, key, player, machine)) return KILN_ERR_NOT_FOUND;

    KilnClientState client{};
    client.size = sizeof client;
    const bool local_host = g_client && g_client->state(&client) == KILN_OK &&
        client.session == KILN_SESSION_HOST && client.local_player == entity;
    remote = !local_host && !lab_bot(player);
    const auto peer = remote ? projected_peer_mask(entity, machine) : g_installed;
    available = effective_available(g_installed, peer, remote, actions);
    projected = remote && (actions & peer) != 0;
    if ((actions & Build) && !(g_installed & Build)) reason = "building hold requires qualified placement, removal, and undo gates";
    else if ((actions & Dodge) && !(g_installed & Dodge)) reason = "dodge hold has no qualified pre-cost gate";
    else if (actions & ~g_installed) reason = "a required game action gate is unavailable on this build";
    else if (actions & ~available) reason = "the player's connection lacks a ready projection for the requested actions";
    return KILN_OK;
}

KilnResult KILN_CALL status(KilnEntity entity, uint64_t player_stamp, uint32_t actions, KilnPlayerHoldStatus* out) {
    if (!entity || !player_stamp || !actions || (actions & ~All) || !out || out->size < sizeof *out)
        return KILN_ERR_INVALID_ARGUMENT;
    KilnPlayerHoldStatus result{};
    result.size = sizeof result;
    PlayerKey key{};
    const char* reason = "";
    bool remote = false, projected = false;
    const auto rc = player_availability(entity, player_stamp, actions, key, result.available, reason, remote, projected);
    if (rc != KILN_OK) return rc;
    std::lock_guard lock(g_mutex);
    result.held = g_holds.mask(key);
    std::snprintf(result.reason, sizeof result.reason, "%s", reason);
    *out = result;
    return KILN_OK;
}

KilnResult KILN_CALL acquire_ex(KilnOwner owner, KilnEntity entity, uint64_t player_stamp, uint32_t actions,
                                uint32_t flags, KilnHandle* out) {
    if (out) *out = 0;
    if (!owner || !entity || !player_stamp || !actions || (actions & ~All) ||
        (flags & ~KILN_PLAYER_HOLD_FLAG_CUT_RUNNING) || !out)
        return KILN_ERR_INVALID_ARGUMENT;
    const bool cut_running = (flags & KILN_PLAYER_HOLD_FLAG_CUT_RUNNING) != 0;
    PlayerKey key{};
    uint32_t available = 0;
    const char* reason = "";
    bool remote = false, projected = false;
    const auto rc = player_availability(entity, player_stamp, actions, key, available, reason, remote, projected);
    if (rc != KILN_OK) return rc;
    if (available != actions) return KILN_ERR_UNAVAILABLE;
    if (cut_running && !g_cut_installed) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mutex);
    uint32_t grants = 0;
    if (g_owners->grants(owner, &grants) != KILN_OK) return KILN_ERR_REVOKED;
    if (projected && !g_bridge.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    // A remote player's hold is a remote one from the start: a game that is still connecting gets it once it is ready.
    *out = g_holds.acquire(owner, key, actions, available, remote, cut_running);
    refresh_active();
    return *out ? KILN_OK : KILN_ERR_BUFFER_TOO_SMALL;
}

KilnResult KILN_CALL acquire(KilnOwner owner, KilnEntity entity, uint64_t player_stamp, uint32_t actions, KilnHandle* out) {
    return acquire_ex(owner, entity, player_stamp, actions, KILN_PLAYER_HOLD_FLAG_NONE, out);
}

KilnResult KILN_CALL release(KilnOwner owner, KilnHandle hold) {
    std::lock_guard lock(g_mutex);
    if (!g_holds.release(owner, hold)) return KILN_ERR_INVALID_ARGUMENT;
    unblock_keys();
    refresh_active();
    return KILN_OK;
}

KilnResult KILN_CALL is_installed(KilnOwner owner, KilnHandle handle, uint32_t* out) {
    if (!owner || !handle || !out) return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    if (!in_server_tick()) return KILN_ERR_WRONG_THREAD;
    Holds::Hold hold{};
    {
        std::lock_guard lock(g_mutex);
        const auto* live = g_holds.find(owner, handle);
        if (!live) return KILN_OK;
        hold = *live;
    }
    PlayerKey key{};
    KilnPlayer player{};
    uint32_t machine = 0;
    if (!server_key(hold.player.entity, hold.player.connection, key, player, machine) || key != hold.player) return KILN_OK;
    uint32_t projected_needed = 0;
    if (hold.remote) {
        const auto peer = projected_peer_mask(player.entity, machine);
        const uint32_t client_needed = hold.actions & ClientRequired;
        if ((peer & client_needed) != client_needed) return KILN_OK;
        projected_needed = hold.actions & peer;
    }
    std::lock_guard lock(g_mutex);
    *out = g_holds.find(owner, handle) &&
           (!hold.remote || projected_needed == 0 || g_confirmed[key.entity - 1].covers(hold, machine, projected_needed));
    return KILN_OK;
}

const KilnPlayerActionHoldsApi kTable{
    {sizeof(KilnPlayerActionHoldsApi), KILN_PLAYER_ACTION_HOLDS_VERSION},
    &status, &acquire, &release, &is_installed, &acquire_ex
};

uint32_t KILN_CALL installed() { return g_installed; }

bool linked(KilnOwner owner) { return owner && g_bridge.load(std::memory_order_acquire) == owner; }

KilnResult KILN_CALL attach(KilnOwner owner, KilnPlayerHoldsPeer peer) {
    if (!owner || !peer) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_installed) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mutex);
    uint32_t grants = 0;
    if (g_owners->grants(owner, &grants) != KILN_OK) return KILN_ERR_REVOKED;
    if (g_bridge.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    g_bridge.store(owner, std::memory_order_release);
    g_peer_mask.store(peer, std::memory_order_release);
    return KILN_OK;
}

uint32_t KILN_CALL server_active(KilnOwner owner) {
    return linked(owner) && g_server_active.load(std::memory_order_acquire);
}

uint32_t KILN_CALL server_state_ex(KilnOwner owner, KilnEntity entity, uint64_t stamp, uint32_t machine,
                                   uint64_t* world, uint64_t* newest, uint32_t* cut_out) {
    if (cut_out) *cut_out = 0;
    if (!world || !newest) return 0;
    *world = *newest = 0;
    if (!linked(owner) || !in_server_tick()) return 0;
    PlayerKey key{};
    KilnPlayer player{};
    uint32_t current_machine = 0;
    if (!server_key(entity, stamp, key, player, current_machine) || current_machine != machine)
        return 0;
    std::lock_guard lock(g_mutex);
    const auto snapshot = g_holds.snapshot(key);
    *world = key.world;
    *newest = snapshot.newest;
    if (cut_out) *cut_out = snapshot.cut;
    return snapshot.actions;
}

uint32_t KILN_CALL server_state(KilnOwner owner, KilnEntity entity, uint64_t stamp, uint32_t machine,
                                uint64_t* world, uint64_t* newest) {
    return server_state_ex(owner, entity, stamp, machine, world, newest, nullptr);
}

KilnResult KILN_CALL server_confirm(KilnOwner owner, KilnEntity entity, uint64_t stamp, uint32_t machine,
                                    uint64_t world, uint64_t newest, uint32_t actions) {
    if (!linked(owner)) return KILN_ERR_REVOKED;
    if (!in_server_tick()) return KILN_ERR_WRONG_THREAD;
    if (!world || (actions && (!newest || (actions & ~g_installed)))) return KILN_ERR_INVALID_ARGUMENT;
    PlayerKey key{};
    KilnPlayer player{};
    uint32_t current_machine = 0;
    if (!server_key(entity, stamp, key, player, current_machine) || key.world != world || current_machine != machine)
        return KILN_ERR_NOT_FOUND;
    std::lock_guard lock(g_mutex);
    g_confirmed[entity - 1] = {key, newest, machine, actions};
    return KILN_OK;
}

void KILN_CALL server_peer_ended(KilnOwner owner, KilnEntity entity, uint64_t disconnected) {
    if (!linked(owner) || !entity || entity > kPlayers || !disconnected) return;
    std::lock_guard lock(g_mutex);
    g_holds.remove_remote(entity, disconnected);
    auto& confirmation = g_confirmed[entity - 1];
    if (confirmation.player.connection == disconnected) confirmation = {};
    unblock_keys();
    refresh_active();
}

uint64_t client_session_for(KilnEntity entity) {
    KilnClientState client{};
    client.size = sizeof client;
    return g_client && g_client->state(&client) == KILN_OK && client.session == KILN_SESSION_REMOTE &&
           entity && client.local_player == entity ? client.client_session : 0;
}

KilnResult KILN_CALL client_replace_ex(KilnOwner owner, uint64_t link, uint64_t revision, KilnEntity entity,
                                       uint32_t actions, uint32_t cut, uint64_t* out) {
    if (!linked(owner)) return KILN_ERR_REVOKED;
    if (!out || !link || !revision || !entity || (actions & ~g_installed) || (cut & ~actions))
        return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    const auto session = client_session_for(entity);
    if (!session) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mutex);
    const auto previous_player = g_projection.entity();
    if (!g_projection.update(session, entity, link, revision, actions, g_installed, cut) &&
        !g_projection.matches(session, entity, link, revision, actions, cut))
        return KILN_ERR_NOT_FOUND;
    if (link != g_client_link || previous_player != entity) clear_client_keys();
    if (!(actions & Block)) unblock_keys();
    g_client_link = link;
    g_projecting = actions != 0;
    refresh_active();
    *out = session;
    return KILN_OK;
}

KilnResult KILN_CALL client_replace(KilnOwner owner, uint64_t link, uint64_t revision, KilnEntity entity, uint32_t actions,
                                    uint64_t* out) {
    return client_replace_ex(owner, link, revision, entity, actions, 0, out);
}

uint32_t KILN_CALL client_installed_ex(KilnOwner owner, uint64_t link, uint64_t revision, KilnEntity entity,
                                       uint32_t actions, uint32_t cut, uint64_t session) {
    if (!linked(owner) || !session || client_session_for(entity) != session) return 0;
    std::lock_guard lock(g_mutex);
    return g_projection.matches(session, entity, link, revision, actions, cut);
}

uint32_t KILN_CALL client_installed(KilnOwner owner, uint64_t link, uint64_t revision, KilnEntity entity, uint32_t actions,
                                    uint64_t session) {
    return client_installed_ex(owner, link, revision, entity, actions, 0, session);
}

void KILN_CALL client_clear(KilnOwner owner, uint64_t link) {
    if (!linked(owner)) return;
    std::lock_guard lock(g_mutex);
    if (g_client_link != link) return;
    g_projection.clear();
    g_projecting = false;
    g_client_link = 0;
    clear_client_keys();
    refresh_active();
}

const KilnPlayerHoldsLink kLink{
    {sizeof(KilnPlayerHoldsLink), 2}, &installed, &attach, &server_active, &server_state, &server_confirm, &server_peer_ended,
    &client_replace, &client_installed, &client_clear, &server_state_ex, &client_replace_ex, &client_installed_ex
};

bool lookup_symbol(const char* name, uintptr_t& addr) {
    addr = 0;
    return g_api->symbol(str(name), &addr) == KILN_OK && addr != 0;
}

template <class Fn> bool lookup_fn(const char* name, Fn& out) {
    uintptr_t addr = 0;
    if (!lookup_symbol(name, addr)) return false;
    out = reinterpret_cast<Fn>(addr);
    return true;
}

bool hook(MidHook2& h, const char* name, void (*fn)(KilnRegisters&)) {
    uintptr_t site = 0;
    return lookup_symbol(name, site) && h.install(g_api, g_owner, site, fn, name);
}

// A checked hook is asked for once, at the start: what a refusal costs is said here, or nobody learns why.
void hold_lost(const char* what) {
    char line[160];
    std::snprintf(line, sizeof line, "action holds: mods cannot hold back %s until the next start: a hook was not installed", what);
    g_api->log(g_owner, KILN_LOG_WARN, str(line));
}

bool hook_checked(MidHook2& h, const char* name, void (*fn)(KilnRegisters&), uintptr_t* out_site = nullptr) {
    uintptr_t site = 0;
    if (!lookup_symbol(name, site) || !h.install_checked(g_api, g_owner, site, fn, name)) return false;
    if (out_site) *out_site = site;
    return true;
}

bool install_building() {
    if (!g_layout.building || !g_layout.building_primary || !g_layout.building_context || !g_api->feature(str("players.action_hold_building")))
        return false;
    struct Site {
        const char* name;
        const char* next;
        void (*callback)(KilnRegisters&);
    };
    const Site sites[BuildingPrograms]{
        {"playerHolds/BuildBlueprint", "playerHolds/BuildBlueprintNext", &on_blueprint},
        {"playerHolds/BuildProp", "playerHolds/BuildPropNext", &on_prop},
        {"playerHolds/BuildDismantle", "playerHolds/BuildDismantleNext", &on_dismantle},
        {"playerHolds/BuildUndo", "playerHolds/BuildUndoNext", &on_undo},
    };
    for (size_t i = 0; i < std::size(sites); ++i) {
        const auto& s = sites[i];
        if (!lookup_symbol(s.next, g_building_next[i]) || !hook_checked(g_building[i], s.name, s.callback)) {
            for (auto& installed : g_building) installed.revoke();
            hold_lost("building");
            return false;
        }
    }
    return true;
}

void install_extended() {
    if (!layout_constant("playerHolds/pcas.ctx", g_layout.pcas_ctx)) return;

    // UseItem: ConsumableStart -> ConsumableSkip
    if (g_api->feature(str("players.action_hold_use_item")) &&
        lookup_symbol("playerHolds/ConsumableSkip", g_consumable_skip)) {
        if (hook_checked(g_consumable, "playerHolds/ConsumableStart", &on_consumable_start)) g_installed |= UseItem;
        else hold_lost("using items");
    }

    // Attack & Cast: RangedUpdate + WeaponStart + SpecialAbility -> SpecialAbilitySkip
    const bool want_attack = g_api->feature(str("players.action_hold_attack")) != 0;
    const bool want_cast = g_api->feature(str("players.action_hold_cast")) != 0;
    if ((want_attack || want_cast) && g_layout.has_ranged_layout && g_layout.has_item_slot) {
        uintptr_t weapon_site = 0;
        if (lookup_symbol("playerHolds/SpecialAbilitySkip", g_special_ability_skip) &&
            hook(g_ranged, "playerHolds/RangedUpdate", &on_ranged) &&
            hook_checked(g_weapon, "playerHolds/WeaponStart", &on_weapon_start, &weapon_site) &&
            hook_checked(g_special_ability, "playerHolds/SpecialAbility", &on_special_ability)) {
            g_weapon_skip = weapon_site + 16;  // right after `call weapon_start` (mov/lea/lea/call = 16 B)
            if (want_attack) g_installed |= Attack;
            if (want_cast) g_installed |= Cast;
        } else {
            g_ranged.revoke();
            g_weapon.revoke();
            g_special_ability.revoke();
            hold_lost("attacks and spells");
        }
    }

    // Shared ActionCut hook for Block LetFinish + Cut (ExternalAbortAndOverride)
    const bool want_block = g_layout.block && g_layout.has_actor_layout &&
                            g_api->feature(str("players.action_hold_block")) &&
                            layout_constant("playerHolds/pcas.actor", g_layout.pcas_actor) &&
                            layout_constant("playerHolds/pcas.consumed", g_layout.pcas_consumed) &&
                            lookup_fn("playerHolds/ActorSlotGet", g_actor_slot_get);
    const bool want_cut = g_layout.has_actor_layout && g_api->feature(str("players.action_hold_cut")) &&
                          layout_constant("playerHolds/pcas.actor", g_layout.pcas_actor) &&
                          layout_constant("playerHolds/pcas.actor_input", g_layout.pcas_actor_input) &&
                          layout_constant("playerHolds/pcas.item_reg", g_layout.pcas_item_reg) &&
                          lookup_fn("playerHolds/ActorSlotGet", g_actor_slot_get) &&
                          lookup_fn("playerHolds/ActorInputWrite", g_actor_input_write) &&
                          lookup_fn("playerHolds/CancelAction", g_cancel_action);
    if ((want_block || want_cut) && hook(g_action_cut, "playerHolds/ActionCut", &on_action_cut)) {
        if (want_block) g_installed |= Block;
        if (want_cut) g_cut_installed = true;
    }
}

void install() {
    KilnBuildInfo build{};
    build.size = sizeof build;
    if (g_api->build_info(&build) != KILN_OK || !build.verified ||
        !g_api->feature(str("qualified/players.action_hold_input"))) {
        g_setup_reason = "action hold gates require a qualified verified game build";
        return;
    }
    if (!g_api->feature(str("world.lifecycle")) ||
        !gate::functions::world::currentEntityId::is_resolved() ||
        g_api->constant(str("storage.kind"), &g_storage_kind) != KILN_OK || g_storage_kind < 0 ||
        g_api->constant(str("world.storage"), &g_world_storage) != KILN_OK || g_world_storage < 0) {
        g_setup_reason = "the game's action input gate or world lifecycle is unavailable";
        return;
    }
    if (!bind_frame_layout(g_layout)) {
        g_setup_reason = "player input and its logical consumer could not be resolved by name";
        return;
    }
    g_owners = service<KilnOwnersInternalApi>(KILN_OWNERS_INTERNAL_SERVICE, 1, offsetof(KilnOwnersInternalApi, owner_id));
    const auto* hooks = hooks_v2(g_api);
    KilnHandle handle = 0;
    if (!g_players || !g_players->get || !g_players->raw_slot || !g_players->subscribe || !g_world || !g_world->in_program ||
        !g_owners || !g_owners->grants ||
        !hooks || hooks->header.size < offsetof(KilnHooksApi, subscribe_owner_retiring) + sizeof(void*) ||
        !hooks->subscribe_owner_retiring || hooks->subscribe_owner_retiring(g_owner, &on_owner_retiring, nullptr, &handle) != KILN_OK ||
        g_players->subscribe(g_owner, &on_player, nullptr, &handle) != KILN_OK ||
        g_api->subscribe_world(g_owner, &on_world, nullptr, &handle) != KILN_OK) {
        g_setup_reason = "action holds require owner, player, and world cleanup";
        return;
    }
    if (!hook(g_frame, "playerHolds/Frame", &on_frame)) {
        g_setup_reason = "the action input gate could not be installed";
        return;
    }
    if (g_layout.move && g_api->feature(str("players.action_hold_movement")) && hook(g_movement, "playerHolds/Movement", &on_movement))
        g_installed |= Move;
    if (g_layout.glide && g_api->feature(str("players.action_hold_glider")) && hook(g_glider, "playerHolds/GliderHint", &on_glider))
        g_installed |= Glide;
    if (g_layout.dodge && g_api->feature(str("players.action_hold_dodge"))) g_installed |= Dodge;
    if (install_building()) g_installed |= Build;
    install_extended();
    if (!g_installed) g_setup_reason = "the player action hold gates are unavailable";
}

}  // namespace

void ready(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    g_players = service<KilnPlayersApi>(KILN_PLAYERS_SERVICE, KILN_PLAYERS_VERSION,
                                       offsetof(KilnPlayersApi, raw_slot) + sizeof(void*));
    g_world = service<KilnWorldApi>(KILN_WORLD_SERVICE, 4, offsetof(KilnWorldApi, in_program) + sizeof(void*));
    g_client = service<KilnClientApi>(KILN_CLIENT_SERVICE, KILN_CLIENT_VERSION, offsetof(KilnClientApi, state) + sizeof(void*));
    if (g_client && !g_client->state) g_client = nullptr;
    install();
    api->register_service(owner, str(KILN_PLAYER_ACTION_HOLDS_SERVICE), &kTable);
    api->register_service(owner, str(KILN_PLAYER_HOLDS_LINK), &kLink);
}
}
