// SPDX-License-Identifier: MIT
// kiln.creatures' template slot (seh.cpp seh_template_slot, behind Ai.Set and Ai.Get) over the game's layout: a component
// that exists per entity only has no slot. Its column reads 0, and there the chunk keeps its links to the next and
// previous chunk, its row count and its list of entities: a private copy put there would break the game's chunk list.
#include <windows.h>

#include <cstdio>
#include <memory>

#include "game_functions/content.g.h"
#include "game_functions/creatures.g.h"
#include "game_functions/items.g.h"
#include "game_functions/world.g.h"
#include "services/game_functions_core.h"
#include "../internal.h"

// seh.cpp's guards, plain here. After every header: the standard library has a __try of its own.
#undef __try
#define __try if (true)
#define __except(...) else
#include "../seh.cpp"
#undef __try
#undef __except

namespace kcr {
const KilnApi* g_api;
KilnOwner g_owner = 1;
Layout L;
Features F;
}  // namespace kcr

namespace {
int g_failed = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "ok  " : "FAIL", what);
    if (!ok) ++g_failed;
}

template <class T>
void put(uint8_t* at, size_t offset, T value) { std::memcpy(at + offset, &value, sizeof value); }

constexpr size_t kStorage = 0x40, kEntityMap = 0x148, kTemplates = 0x30, kColumns = 0x584;
constexpr uint32_t kPlain = kcr::ecs_hash("Enemy01BehaviorState"), kPerEntity = kcr::ecs_hash("FriendSensor"),
                   kAbsent = kcr::ecs_hash("EnemyPhases");
constexpr uint16_t kPlainType = 163, kPerEntityType = 226, kAbsentType = 172;

struct Game {
    alignas(8) uint8_t world[0x400]{}, registry[0x400]{}, archetype[0x1000]{}, chunk[0x4000]{}, record[2][0x40]{};
    uint64_t next_chunk[4]{}, value[4]{};
    uint8_t* records[2] = {record[0], record[1]};

    Game() {
        put(world, kStorage, &registry[0]);
        put(world, kStorage + kEntityMap + 0x10, uint64_t{2});
        put(world, kStorage + kEntityMap + 0x40, &records[0]);
        for (const uint16_t t : {kPlainType, kPerEntityType}) archetype[t / 8] |= 1u << (t % 8);
        put(archetype, kColumns + 2 * kPlainType, uint16_t{0x1000});
        put(chunk, 0, &next_chunk[0]);     // the chunk's link to the next one: readable, as a template value would be
        put(chunk, 0x10, uint32_t{2});
        for (uint32_t row = 0; row < 2; ++row) {
            put(record[row], 0x10, row + 1);
            put(record[row], 0x18, &archetype[0]);
            put(record[row], 0x20, &chunk[0]);
            put(record[row], 0x30, row);
            put(chunk, 0x1000 + row * 8, &value[0]);
        }
    }
};
Game g_game;
uint16_t g_types[3] = {kPlainType, kPerEntityType, kAbsentType};

std::unique_ptr<kiln::gate::GameFunctionsCore> g_gf;
void init_game_functions() {
    kiln::gate::functions::bind(nullptr);
    kiln::gate::GameFunctionsEnv env{};
    env.side = KILN_SIDE_SERVER;
    env.resolve_symbol = [](void*, std::string_view, uintptr_t* out) -> bool { return *out = 0x2000, true; };
    env.install_entry_hook = [](void*, uint32_t, uintptr_t, uint32_t, uint32_t, bool, KilnTypedFn, void*, KilnHandle* out) -> KilnResult {
        return *out = 1, KILN_OK;
    };
    g_gf = std::make_unique<kiln::gate::GameFunctionsCore>(env);
    kiln::gate::functions::bind(g_gf->table());
    KilnHandle fake = 0;
    g_gf->set_fake(
        kiln::gate::functions::creatures::entityMapFind::kStableId,
        [](KilnCallFrame* frame, void*) -> KilnResult {
            const uint32_t id = *reinterpret_cast<const uint32_t*>(frame->gpr[1]);
            frame->rax = id >= 1 && id <= 2 ? id - 1 : ~0ull;
            return KILN_OK;
        },
        nullptr, &fake);
    g_gf->set_fake(
        kiln::gate::functions::items::componentMapFind::kStableId,
        [](KilnCallFrame* frame, void*) -> KilnResult {
            const uint32_t hash = *reinterpret_cast<const uint32_t*>(frame->gpr[1]);
            frame->rax = reinterpret_cast<uint64_t>(hash == kPlain ? &g_types[0] : hash == kPerEntity ? &g_types[1] : hash == kAbsent ? &g_types[2] : nullptr);
            return KILN_OK;
        },
        nullptr, &fake);
}
}  // namespace

int main() {
    init_game_functions();
    kcr::F.slots = true;
    kcr::L.world_storage = kStorage;
    kcr::L.tpl_map = kTemplates;
    kcr::L.entity_map = kEntityMap;
    kcr::L.map_cap = 0x10;
    kcr::L.map_values = 0x40;
    kcr::L.rec_archetype = 0x18;
    kcr::L.rec_chunk = 0x20;
    kcr::L.rec_index = 0x30;
    kcr::L.tpl_columns = kColumns;
    const auto world = reinterpret_cast<uintptr_t>(g_game.world);

    void** slot = nullptr;
    check(kcr::seh_template_slot(world, kPlain, 2, &slot) && slot == reinterpret_cast<void**>(g_game.chunk + 0x1008) && *slot == g_game.value,
          "a component with a template part: the entity's own slot, with the template's value in it");
    slot = nullptr;
    check(kcr::seh_template_slot(world, kPerEntity, 1, &slot) && !slot,
          "a component that exists per entity only: no slot, not the chunk's link to the next chunk");
    check(kcr::seh_template_slot(world, kPerEntity, 2, &slot) && !slot, "nor its link to the previous one");
    check(kcr::seh_template_slot(world, kAbsent, 1, &slot) && !slot, "a component the entity doesn't have: no slot");
    check(!kcr::seh_template_slot(world, kPlain, 3, &slot) && !slot, "an entity that is gone: nothing");
    std::printf(g_failed ? "template_slot_test: %d FAILED\n" : "template_slot_test: all passed\n", g_failed);
    return g_failed ? 1 : 0;
}
