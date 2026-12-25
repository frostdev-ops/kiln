// SPDX-License-Identifier: MIT
#pragma once
// kiln.build: the loot a placed container prop gives (KilnBuildProp.loot, since 1.0). The game's first-open fill
// (random_loot_on_interaction, server 27410843 0x1ae7c0) reads the loot version of the container's node (0x16f460) and
// gives nothing when it equals RandomLootContainer.spawnedLootVersion; a node of 0 has version 1 for good. Its
// default_inventory skips a DefaultInventory marked applied. So "no loot" is version 1, node 0, applied 1, and "fresh
// loot" is version 0 with a node. Header-only so tests/prop_loot_test.cpp runs it over a fake kiln.types.
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <string>

#include "kiln_game_enum.hpp"
#include "services/kiln_build.h"
#include "services/kiln_types.h"

namespace kb {

constexpr uint32_t kNoNodeLootVersion = 1;  // the game's loot version of node 0

// The choice and node `p` asks for; a record without the members asks for the template's own.
// KILN_ERR_INVALID_ARGUMENT for an unknown choice, or a node without KILN_BUILD_LOOT_FRESH.
inline KilnResult prop_loot_arg(const KilnBuildProp* p, uint32_t* loot, uint32_t* node) {
    *loot = KILN_BUILD_LOOT_TEMPLATE;
    *node = 0;
    if (p->size < offsetof(KilnBuildProp, loot) + sizeof(uint32_t)) return KILN_OK;
    if (p->loot > KILN_BUILD_LOOT_FRESH) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t n = p->size >= offsetof(KilnBuildProp, loot_node) + sizeof(uint32_t) ? p->loot_node : 0;
    if (n && p->loot != KILN_BUILD_LOOT_FRESH) return KILN_ERR_INVALID_ARGUMENT;
    *loot = p->loot;
    *node = n;
    return KILN_OK;
}

// keen::ecs::RandomLootContainer and keen::ecs::DefaultInventory on this build.
struct PropLootView {
    bool ok = false;
    uint32_t container_size = 0, defaults_size = 0;
    uint64_t version = 0, node = 0;  // RandomLootContainer.spawnedLootVersion, .parentNodeId (4 bytes each)
    uint64_t applied = 0;            // DefaultInventory.applied (1 byte)
    std::string why;                 // when !ok
};

constexpr uint32_t kMaxLootComponent = 64;

inline PropLootView prop_loot_view(const KilnTypesApi* T) {
    PropLootView v;
    if (!T || !T->type_by_name || !T->type_info || !T->type_field) return v.why = "kiln.types is not available", v;
    v.container_size = kiln::game_enum::type_size(T, "keen::ecs::RandomLootContainer");
    v.defaults_size = kiln::game_enum::type_size(T, "keen::ecs::DefaultInventory");
    const auto field = [T](const char* type, const char* name, uint32_t want, uint32_t size, uint64_t* off) {
        uint32_t n = 0;
        return kiln::game_enum::field(T, type, name, off, &n) && n == want && *off + want <= size;
    };
    if (!v.container_size || v.container_size > kMaxLootComponent ||
        !field("keen::ecs::RandomLootContainer", "spawnedLootVersion", 4, v.container_size, &v.version) ||
        !field("keen::ecs::RandomLootContainer", "parentNodeId", 4, v.container_size, &v.node))
        return v.why = "keen::ecs::RandomLootContainer { spawnedLootVersion, parentNodeId } are not as Kiln writes them", v;
    if (!v.defaults_size || v.defaults_size > kMaxLootComponent ||
        !field("keen::ecs::DefaultInventory", "applied", 1, v.defaults_size, &v.applied))
        return v.why = "keen::ecs::DefaultInventory.applied is not as Kiln writes it", v;
    v.ok = true;
    return v;
}

// The choice on a copy of a RandomLootContainer (v.container_size bytes). `node`: FRESH only; 0 keeps the template's.
inline void prop_loot_container(const PropLootView& v, uint32_t loot, uint32_t node, uint8_t* bytes) {
    if (loot == KILN_BUILD_LOOT_TEMPLATE) return;
    const uint32_t version = loot == KILN_BUILD_LOOT_NONE ? kNoNodeLootVersion : 0;
    std::memcpy(bytes + v.version, &version, sizeof version);
    if (loot == KILN_BUILD_LOOT_NONE || node) std::memcpy(bytes + v.node, &node, sizeof node);
}

// The choice on a copy of a DefaultInventory (v.defaults_size bytes): only NONE changes it.
inline void prop_loot_defaults(const PropLootView& v, uint32_t loot, uint8_t* bytes) {
    if (loot == KILN_BUILD_LOOT_NONE) bytes[v.applied] = 1;
}

}  // namespace kb
