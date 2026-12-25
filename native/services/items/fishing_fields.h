// SPDX-License-Identifier: MIT
// gate: binder itemState (kiln.fishing: where the running build keeps the fields that say what was caught)
// Read from the game's own reflection (kiln.types), so a game update that moves them is followed and one that drops them
// turns fishing.catch_count off with a reason, never a rule for fish that also counts for boots. Host test:
// tests/fishing_runtime_test.cpp.
#pragma once

#include <cstdint>
#include <string>

#include "kiln_game_enum.hpp"

namespace kitems::fishing_fields {

struct Fields {
    int64_t debug_name = -1;       // ItemInfo.debugName (BlobString)
    int64_t fishable_set = -1;     // ItemInfo.fishableItemSetup.isSet (bool)
    int64_t fishable_entity = -1;  // ItemInfo.fishableItemSetup.minigameEntity (a template GUID)
    int64_t spawn_table = -1;      // ServerFishing.selectedSpawnTable (a resource GUID); -1: SpawnTable stays empty
};

inline constexpr const char* kUnsure = "fish cannot be told from boots and treasure on this game build: ";

// False, with a plain reason, when a field that tells a fish from a boot is missing or not of its known size.
inline bool read(const KilnTypesApi* types, Fields* out, std::string* why) {
    *out = Fields{};
    if (!types) return *why = std::string(kUnsure) + "kiln.types is not loaded", false;
    const auto field = [types](const char* type, const char* name, uint32_t bytes) -> int64_t {
        uint64_t offset = 0;
        uint32_t size = 0;
        return kiln::game_enum::field(types, type, name, &offset, &size) && size == bytes ? static_cast<int64_t>(offset) : -1;
    };
    const int64_t setup_size = kiln::game_enum::type_size(types, "keen::fishing::FishableItemSetup");
    const int64_t setup = setup_size ? field("keen::ItemInfo", "fishableItemSetup", static_cast<uint32_t>(setup_size)) : -1;
    if (setup < 0) return *why = std::string(kUnsure) + "ItemInfo.fishableItemSetup is missing", false;
    const int64_t set = field("keen::fishing::FishableItemSetup", "isSet", 1);
    const int64_t entity = field("keen::fishing::FishableItemSetup", "minigameEntity", 16);
    if (set < 0 || entity < 0)
        return *why = std::string(kUnsure) + "FishableItemSetup." + (set < 0 ? "isSet" : "minigameEntity") + " is missing", false;
    out->debug_name = field("keen::ItemInfo", "debugName", 8);
    if (out->debug_name < 0) return *why = std::string(kUnsure) + "ItemInfo.debugName is missing", false;
    out->fishable_set = setup + set;
    out->fishable_entity = setup + entity;
    out->spawn_table = field("keen::ecs::ServerFishing", "selectedSpawnTable", 16);
    return true;
}

}  // namespace kitems::fishing_fields
