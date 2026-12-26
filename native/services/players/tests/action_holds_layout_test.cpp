// SPDX-License-Identifier: MIT
// The 1.0 holds' look-ups (weapon types, equipment slots, the running action) against the game's own type tables: every
// name, size and value action_holds.cpp asks for must be there, or the gates are never put in and nobody is told why.
#include <cassert>
#include <cstdio>
#include <iterator>
#include "../../items/tests/gf_test_shim.h"
#include "../player_input.cpp"
#include "../action_holds.cpp"

namespace holds = kiln::actionholds;

struct Field { const char* name; uint64_t offset; int type; };
struct Value { const char* name; int64_t value; };
struct KilnType { const char* name; uint32_t kind, size, count; int inner; const Field* fields; const Value* values; };
struct Build { const char* name; KilnType* types; size_t count; };

namespace {
#include "game_types.inc"

const Build* g_build = nullptr;
// ItemInfo is a resource type, which the dumps leave out: the part the holds read, over the dump's own EquipmentSlotType.
Field g_item_fields[]{{"equipment", 0x40, 0}}, g_equipment_fields[]{{"slot", 0x08, 0}};
KilnType g_item{"keen::ItemInfo", KILN_TYPE_STRUCT, 0x100, 1, -1, g_item_fields, nullptr};
KilnType g_equipment{"keen::ItemEquipmentInfo", KILN_TYPE_STRUCT, 0x20, 1, -1, g_equipment_fields, nullptr};

const KilnType* by_name(std::string_view name) {
    if (name == g_item.name) return &g_item;
    for (size_t i = 0; i < g_build->count; ++i)
        if (name == g_build->types[i].name) return &g_build->types[i];
    return nullptr;
}

KilnTypesApi table() {
    KilnTypesApi t{};
    t.header.size = sizeof t;
    t.type_by_name = [](KilnStr name) { return by_name({name.ptr, name.len}); };
    t.type_info = [](const KilnType* type, KilnTypeInfo* info) -> KilnResult {
        if (!type) return KILN_ERR_NOT_FOUND;
        info->kind = static_cast<uint8_t>(type->kind);
        info->type_size = type->size;
        info->field_count = type->count;
        info->inner = type->inner < 0 ? nullptr : &g_build->types[type->inner];
        return KILN_OK;
    };
    t.type_field = [](const KilnType* type, uint32_t i, KilnTypeField* out) -> KilnResult {
        if (!type->fields || i >= type->count) return KILN_ERR_NOT_FOUND;
        const auto& f = type->fields[i];
        out->name = holds::str(f.name);
        out->offset = f.offset;
        out->type = type == &g_item ? &g_equipment
                  : type == &g_equipment ? by_name("keen::EquipmentSlotType")
                  : f.type < 0 ? nullptr : &g_build->types[f.type];
        return KILN_OK;
    };
    t.type_enum = [](const KilnType* type, uint32_t i, KilnStr* name, int64_t* value) -> KilnResult {
        if (!type->values || i >= type->count) return KILN_ERR_NOT_FOUND;
        *name = holds::str(type->values[i].name);
        *value = type->values[i].value;
        return KILN_OK;
    };
    return t;
}
}  // namespace

int main() {
    const auto types = table();
    int failed = 0;
    for (const auto& build : kBuilds) {
        g_build = &build;
        holds::FrameLayout l{};
        holds::bind_extended_layout(types, l);
        const holds::RangedWeaponIds ranged{};
        const holds::EquipmentSlotIds equip{};
        const holds::ActionTriggerIds triggers{};
        const bool ok = l.has_ranged_layout && l.has_item_slot && l.has_actor_layout && l.item_slot == 0x48 && l.actor_pb_state &&
            l.actor_trigger_type && l.actor_used_item && std::memcmp(&l.ranged_ids, &ranged, sizeof ranged) == 0 &&
            std::memcmp(&l.equip_ids, &equip, sizeof equip) == 0 && std::memcmp(&l.trigger_ids, &triggers, sizeof triggers) == 0;
        if (!ok) {
            ++failed;
            std::fprintf(stderr, "%s: ranged %d, item slot %d, actor %d (state +%zu, trigger +%zu, item +%zu)\n", build.name,
                         l.has_ranged_layout, l.has_item_slot, l.has_actor_layout, l.actor_pb_state, l.actor_trigger_type,
                         l.actor_used_item);
        }
    }
    assert(!failed);
    std::printf("action hold layouts: %zu game builds\n", std::size(kBuilds));
}
