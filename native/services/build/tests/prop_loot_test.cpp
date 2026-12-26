// SPDX-License-Identifier: MIT
// Host test of prop_loot.h (since 1.0): the loot choice a place request asks for (an older record asks for the
// template's own; an unknown choice or a node without "fresh" is refused), Kiln's view of
// keen::ecs::RandomLootContainer and keen::ecs::DefaultInventory checked against a fake kiln.types with the layout of
// server 27410843 and client 27410447 (sigdb/types), and the bytes each choice writes.
#include <cstdio>
#include <cstring>
#include <vector>

#include "../prop_loot.h"

namespace {
int failures = 0;
#define CHECK(c)                                                       \
    do {                                                               \
        if (!(c)) {                                                    \
            std::fprintf(stderr, "%s:%d: CHECK(%s)\n", __FILE__, __LINE__, #c); \
            ++failures;                                                \
        }                                                              \
    } while (0)

struct FakeType;
struct FakeField {
    const char* name;
    const FakeType* type;
    uint64_t offset;
};
struct FakeType {
    const char* qualified;
    uint32_t size;
    uint8_t kind;
    std::vector<FakeField> fields;
};
FakeType t_u32{"keen::uint32", 4, KILN_TYPE_U32, {}};
FakeType t_bool{"keen::bool", 1, KILN_TYPE_BOOL, {}};
FakeType t_ref{"keen::ecs::DefaultInventoryReference", 16, KILN_TYPE_STRUCT, {}};
FakeType t_node{"keen::LootContainerId", 4, KILN_TYPE_STRUCT, {}};
FakeType t_rlc{"keen::ecs::RandomLootContainer", 12, KILN_TYPE_STRUCT,
               {{"spawnedLootVersion", &t_u32, 0}, {"parentNodeId", &t_node, 4}, {"defaultLabelsId", &t_node, 8}}};
FakeType t_def{"keen::ecs::DefaultInventory", 20, KILN_TYPE_STRUCT,
               {{"defaultInventory", &t_ref, 0}, {"keepOnRandomLoot", &t_bool, 16}, {"applied", &t_bool, 17}}};
std::vector<FakeType*> all{&t_u32, &t_bool, &t_ref, &t_node, &t_rlc, &t_def};

const KilnType* KILN_CALL by_name(KilnStr n) {
    for (FakeType* t : all)
        if (std::strlen(t->qualified) == n.len && std::memcmp(t->qualified, n.ptr, n.len) == 0)
            return reinterpret_cast<const KilnType*>(t);
    return nullptr;
}
KilnResult KILN_CALL info(const KilnType* type, KilnTypeInfo* out) {
    const auto* t = reinterpret_cast<const FakeType*>(type);
    out->name = out->qualified_name = KilnStr{t->qualified, std::strlen(t->qualified)};
    out->type_size = t->size;
    out->kind = t->kind;
    out->field_count = static_cast<uint32_t>(t->fields.size());
    out->inner = nullptr;
    return KILN_OK;
}
KilnResult KILN_CALL field(const KilnType* type, uint32_t i, KilnTypeField* out) {
    const auto* t = reinterpret_cast<const FakeType*>(type);
    if (i >= t->fields.size()) return KILN_ERR_NOT_FOUND;
    out->name = KilnStr{t->fields[i].name, std::strlen(t->fields[i].name)};
    out->type = reinterpret_cast<const KilnType*>(t->fields[i].type);
    out->offset = t->fields[i].offset;
    return KILN_OK;
}

void request() {
    KilnBuildProp p{};
    uint32_t loot = 9, node = 9;
    p.size = static_cast<uint32_t>(offsetof(KilnBuildProp, loot));  // a record from before the members
    p.loot = 2;                                                      // (not read)
    p.loot_node = 7;                                                 // (not read either)
    CHECK(kb::prop_loot_arg(&p, &loot, &node) == KILN_OK && loot == KILN_BUILD_LOOT_TEMPLATE && node == 0);
    p.size = sizeof p;
    p.loot = KILN_BUILD_LOOT_TEMPLATE;
    p.loot_node = 0;
    CHECK(kb::prop_loot_arg(&p, &loot, &node) == KILN_OK && loot == KILN_BUILD_LOOT_TEMPLATE);
    p.loot = KILN_BUILD_LOOT_NONE;
    CHECK(kb::prop_loot_arg(&p, &loot, &node) == KILN_OK && loot == KILN_BUILD_LOOT_NONE && node == 0);
    p.loot_node = 0x26ad4;  // a node goes with "fresh" only
    CHECK(kb::prop_loot_arg(&p, &loot, &node) == KILN_ERR_INVALID_ARGUMENT);
    p.loot = KILN_BUILD_LOOT_FRESH;
    CHECK(kb::prop_loot_arg(&p, &loot, &node) == KILN_OK && loot == KILN_BUILD_LOOT_FRESH && node == 0x26ad4);
    p.loot = 3;
    CHECK(kb::prop_loot_arg(&p, &loot, &node) == KILN_ERR_INVALID_ARGUMENT);
}

void views() {
    KilnTypesApi T{};
    T.type_by_name = by_name;
    T.type_info = info;
    T.type_field = field;
    const kb::PropLootView v = kb::prop_loot_view(&T);
    CHECK(v.ok && v.container_size == 12 && v.defaults_size == 20 && v.version == 0 && v.node == 4 && v.applied == 17);
    CHECK(!kb::prop_loot_view(nullptr).ok);
    // a field that moved out of the component, or one of another width, turns the choice off
    t_def.fields[2].offset = 20;
    CHECK(!kb::prop_loot_view(&T).ok);
    t_def.fields[2].offset = 17;
    t_rlc.fields[0].type = &t_bool;
    CHECK(!kb::prop_loot_view(&T).ok);
    t_rlc.fields[0].type = &t_u32;
    CHECK(kb::prop_loot_view(&T).ok);
}

void bytes() {
    kb::PropLootView v;
    v.ok = true;
    v.container_size = 12;
    v.defaults_size = 20;
    v.version = 0;
    v.node = 4;
    v.applied = 17;
    const uint32_t labels = 0xfeed, old_version = 5, old_node = 0x1111;
    uint8_t c[12];
    const auto reset = [&] {
        std::memcpy(c, &old_version, 4);
        std::memcpy(c + 4, &old_node, 4);
        std::memcpy(c + 8, &labels, 4);
    };
    const auto at = [&](size_t off) {
        uint32_t x = 0;
        std::memcpy(&x, c + off, 4);
        return x;
    };
    reset();
    kb::prop_loot_container(v, KILN_BUILD_LOOT_TEMPLATE, 0, c);
    CHECK(at(0) == old_version && at(4) == old_node && at(8) == labels);
    reset();
    kb::prop_loot_container(v, KILN_BUILD_LOOT_NONE, 0, c);
    CHECK(at(0) == kb::kNoNodeLootVersion && at(4) == 0 && at(8) == labels);
    reset();
    kb::prop_loot_container(v, KILN_BUILD_LOOT_FRESH, 0x26ad4, c);
    CHECK(at(0) == 0 && at(4) == 0x26ad4 && at(8) == labels);
    reset();
    kb::prop_loot_container(v, KILN_BUILD_LOOT_FRESH, 0, c);  // no node known: the template's stays
    CHECK(at(0) == 0 && at(4) == old_node && at(8) == labels);

    uint8_t d[20]{};
    kb::prop_loot_defaults(v, KILN_BUILD_LOOT_FRESH, d);
    CHECK(d[17] == 0);
    kb::prop_loot_defaults(v, KILN_BUILD_LOOT_NONE, d);
    CHECK(d[17] == 1 && d[16] == 0);
}
}  // namespace

int main() {
    request();
    views();
    bytes();
    if (failures) {
        std::fprintf(stderr, "prop_loot_test: %d failure(s)\n", failures);
        return 1;
    }
    std::puts("prop_loot_test: ok");
    return 0;
}
