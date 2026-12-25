// SPDX-License-Identifier: MIT
// The materials of a cook, checked against earlier builds and built on several threads (prepare.cpp). The results come back in the order
// of the work, and pack.cpp hands them on in that order: what a cook gives does not depend on the number of threads.
#pragma once
#include <optional>

#include "vfxcook.h"

namespace kvb {

// One block of a mod's "materials" section, as parsed.
struct MaterialBlock {
    MaterialDef def;
    uint64_t definition = 0;
    std::string definition_text;
};

struct MaterialWork {
    const ModInput* mod = nullptr;
    size_t nth = 0;  // which of the mods, from 1
    const MaterialBlock* block = nullptr;
};

// A texture that was decoded for a material, for the warning a large one gets.
struct LoadedImage {
    std::string rel;
    uint32_t w = 0, h = 0;
};

struct PreparedMaterial {
    std::string error;  // empty: built, else why not ("<where>.<field>: why")
    std::string note;   // why a carried record was not used
    bool carried = false, reused = false;
    BuiltMaterial built;
    std::vector<MaterialMap> maps;    // none when taken from a record of this process (reused)
    std::vector<ContentHash> chains;  // each map's encoded chain
    std::vector<LoadedImage> loaded;  // in the order material_maps would have read them
    std::optional<MaterialRecord> record;  // for CookOptions::record_material
};

std::vector<PreparedMaterial> prepare_materials(const std::vector<MaterialWork>& work, size_t mods, const CookOptions& opt, const ReadFile& read);

}  // namespace kvb
