// SPDX-License-Identifier: MIT
// kiln.world's read of a template value (template_component, template_read) over the game's own memory layout: the
// component registry, an entity's record, its template's list of values, an archetype and a chunk, laid out as both
// supported builds do (docs/re/world.md "Template values"), with GetTemplateComponent as the game's code does it: it
// asks the archetype's one component bitset and then trusts the slot, whatever is in it.
#include "services/game_functions_core.h"
#include "../ecs_lookup.h"
#include "../entities.cpp"

#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <memory>
#include <string>
#include <string_view>
#include <vector>

#include <sys/mman.h>
#include <sys/uio.h>
#include <unistd.h>

namespace kw {
const KilnApi* g_api;
KilnOwner g_owner = 1;
Layout L;
Features F;
std::atomic<uintptr_t> g_world{0};
thread_local bool t_in_program = false;
uint32_t KILN_CALL in_program() { return t_in_program; }

// As the service's __try: a copy from memory that isn't there says so instead of ending the process.
bool seh_copy(void* out, const void* source, size_t size) {
    iovec to{out, size}, from{const_cast<void*>(source), size};
    return process_vm_readv(getpid(), &to, 1, &from, 1, 0) == static_cast<ssize_t>(size);
}
std::vector<std::string> g_log;
void logf(int, const char* format, ...) {
    char line[512];
    va_list args;
    va_start(args, format);
    std::vsnprintf(line, sizeof line, format, args);
    va_end(args);
    g_log.emplace_back(line);
}
}  // namespace kw

namespace {
int g_failed = 0;
void check(bool ok, const std::string& what) {
    std::printf("%s %s\n", ok ? "ok  " : "FAIL", what.c_str());
    if (!ok) ++g_failed;
}

// The game's layout, server build 27410843 and client build 27410846 alike.
constexpr size_t kStorage = 0x100;           // 0xe195c0 in the game: the storage in the world
constexpr size_t kEntityMap = 0x148;         // in the storage
constexpr size_t kTemplates = 0x30;          // the registry's map from a component's name hash to its number
constexpr size_t kLayoutAt = 0x18, kChunkAt = 0x20, kTemplateAt = 0x28, kRowAt = 0x30, kIdAt = 0x10;  // an entity's record
constexpr size_t kValuesAt = 0x88;           // in a template: {entries, count}, an entry {u16 component, .., value at +8}
constexpr size_t kColumns = 0x584;           // in an archetype: u16 per component, 0 where the type has no template part
constexpr size_t kChunkHeader = 0x20;

template <class T>
void put(std::vector<uint8_t>& at, size_t offset, T value) { std::memcpy(at.data() + offset, &value, sizeof value); }
template <class T>
T get(uintptr_t at) { T v; std::memcpy(&v, reinterpret_cast<const void*>(at), sizeof v); return v; }

// The game's hash map: capacity, occupancy bits, keys and values, probed one by one from the key's hash.
struct Map {
    static constexpr uint64_t kSlots = 256;
    std::vector<uint64_t> bits = std::vector<uint64_t>(kSlots / 64);
    std::vector<uint32_t> keys = std::vector<uint32_t>(kSlots);
    std::vector<uint8_t> values = std::vector<uint8_t>(kSlots * 8);
    uint32_t count = 0;
    template <class V>
    void add(uint32_t key, uint32_t hash, V value) {
        uint64_t i = hash & (kSlots - 1);
        while ((bits[i / 64] >> (i % 64)) & 1) i = (i + 1) & (kSlots - 1);
        bits[i / 64] |= 1ull << (i % 64);
        keys[i] = key;
        std::memcpy(values.data() + i * sizeof value, &value, sizeof value);
        ++count;
    }
    void store(std::vector<uint8_t>& into, size_t at) const {
        put(into, at + 8, bits.data());
        put(into, at + 0x10, kSlots);
        put(into, at + 0x28, keys.data());
        put(into, at + 0x40, values.data());
        put(into, at + 0x54, count);
    }
};

// Component numbers and name hashes of the test's world.
enum : uint16_t { kFilled = 70, kDynamicOnly = 71, kNotListed = 72, kEmpty = 73, kLost = 74, kSwapped = 75, kMissing = 76, kNumbers = 640 };
constexpr uint32_t hash_of(uint16_t type) { return 0x9e3779b9u * type; }
constexpr uint32_t kSize = 24;

uintptr_t g_gone = 0;                                       // an address nothing is mapped at
struct Value { uint8_t bytes[kSize]; };
const Value kOwn{{1, 2, 3}}, kOther{{9, 9, 9}}, kPrivate{{7, 7, 7}};

struct Entry { uint16_t type; uint16_t pad[3]; const void* value; };
static_assert(sizeof(Entry) == 16);

struct Game {
    std::vector<uint8_t> world = std::vector<uint8_t>(0x800), registry = std::vector<uint8_t>(0x400),
                         archetype = std::vector<uint8_t>(0x1000), chunk = std::vector<uint8_t>(0x4000), info = std::vector<uint8_t>(0xa8);
    std::vector<std::vector<uint8_t>> records;
    std::vector<Entry> values;
    Map types, entities;

    void has(uint16_t type, uint16_t column) {
        archetype[type / 8] |= 1u << (type % 8);
        put(archetype, kColumns + 2 * type, column);
    }
    uintptr_t slot(uint32_t row, uint16_t type) const {
        return reinterpret_cast<uintptr_t>(chunk.data()) + get<uint16_t>(reinterpret_cast<uintptr_t>(archetype.data()) + kColumns + 2 * type) + row * 8ull;
    }
    void fill(uint32_t row, uint16_t type, uintptr_t value) { std::memcpy(reinterpret_cast<void*>(slot(row, type)), &value, 8); }

    // `bushes` entities 1.. of one template in one chunk, as the game lays out a hazelnut bush.
    explicit Game(uint32_t bushes) {
        for (const uint16_t t : {kFilled, kDynamicOnly, kNotListed, kEmpty, kLost, kSwapped, kMissing}) types.add(hash_of(t), hash_of(t), t);
        types.store(registry, kTemplates);
        has(kFilled, 0x1000);
        has(kDynamicOnly, 0);          // no template part: the layout never gives it a column
        has(kNotListed, 0x1400);       // a template part, but this template names only the per-entity half
        has(kEmpty, 0x1800);
        has(kLost, 0x1c00);
        has(kSwapped, 0x2000);
        // the chunk's header (next, previous, rows and flags) and its list of entities
        put(chunk, 0x10, uint32_t{bushes});
        put(chunk, 0x14, uint16_t{0x40});
        for (const uint16_t t : {kFilled, kEmpty, kLost, kSwapped})
            values.push_back({t, {}, t == kLost ? reinterpret_cast<const void*>(g_gone) : &kOwn});
        // more of its values, so that the list has a place for every component number of the test (see "put back" below)
        values.resize(kMissing + 1, Entry{600, {}, &kOther});
        put(info, kValuesAt, values.data());
        put(info, kValuesAt + 8, uint64_t{values.size()});
        records.resize(bushes);
        for (uint32_t row = 0; row < bushes; ++row) {
            auto& r = records[row];
            const uint32_t id = row + 1;
            r.resize(0x40);
            put(r, kIdAt, id);
            put(r, kLayoutAt, archetype.data());
            put(r, kChunkAt, chunk.data());
            put(r, kTemplateAt, info.data());
            put(r, kRowAt, row);
            entities.add(id, kw::ecs::engine::id_hash(id), r.data());
            put(chunk, 0x40 + row * 16, &kOther);                // the entity list: pointers of other things
            fill(row, kFilled, reinterpret_cast<uintptr_t>(&kOwn));
            fill(row, kSwapped, reinterpret_cast<uintptr_t>(&kPrivate));
            fill(row, kEmpty, 0);
            fill(row, kLost, g_gone);
            fill(row, kNotListed, row % 2 ? g_gone : reinterpret_cast<uintptr_t>(&kOther));   // what the chunk held before
        }
        entities.store(world, kStorage + kEntityMap);
        put(world, kStorage, registry.data());
    }
};
Game* g_game = nullptr;

// The game's GetTemplateComponent (server 0x653850 and 0x653770).
const void* game_answer(uint32_t hash, uint32_t entity) {
    uint16_t type = 0;
    if (!kw::map_find_u16(reinterpret_cast<uintptr_t>(g_game->registry.data()) + kTemplates, hash, &type)) return nullptr;
    if (!entity || entity > g_game->records.size()) return nullptr;
    const auto rec = reinterpret_cast<uintptr_t>(g_game->records[entity - 1].data());
    const auto layout = get<uintptr_t>(rec + kLayoutAt);
    if (!((get<uint64_t>(layout + type / 64 * 8) >> (type % 64)) & 1)) return nullptr;
    return get<const void*>(get<uintptr_t>(rec + kChunkAt) + get<uint16_t>(layout + kColumns + 2 * type) + get<uint32_t>(rec + kRowAt) * 8ull);
}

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
        kiln::gate::functions::world::getTemplateComponent::kStableId,
        [](KilnCallFrame* frame, void*) -> KilnResult {
            frame->rax = reinterpret_cast<uint64_t>(game_answer(static_cast<uint32_t>(frame->gpr[1]), static_cast<uint32_t>(frame->gpr[2])));
            return KILN_OK;
        },
        nullptr, &fake);
}

// kiln.types: every component of the test is 24 bytes.
int g_size_reads = 0;
KilnTypesApi g_types{};
const void* types_service(KilnStr name, uint32_t) {
    return std::string_view(name.ptr, name.len) == KILN_TYPES_SERVICE ? &g_types : nullptr;
}

std::string hex(const void* p) {
    char b[32];
    std::snprintf(b, sizeof b, "%p", p);
    return b;
}
}  // namespace

int main() {
    const long page = sysconf(_SC_PAGESIZE);
    void* hole = mmap(nullptr, page, PROT_READ, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    munmap(hole, page);
    g_gone = reinterpret_cast<uintptr_t>(hole) + 0x10;
    init_game_functions();
    g_types.header.size = sizeof g_types;
    g_types.type_by_hash = [](uint32_t hash) { return reinterpret_cast<const KilnType*>(static_cast<uintptr_t>(hash)); };
    g_types.type_info = [](const KilnType* type, KilnTypeInfo* out) -> KilnResult {
        ++g_size_reads;
        out->hash = static_cast<uint32_t>(reinterpret_cast<uintptr_t>(type));
        out->type_size = kSize;
        return KILN_OK;
    };
    KilnApi api{};
    api.on_tick_thread = [] { return true; };
    api.service = [](KilnStr name, uint32_t version) { return types_service(name, version); };
    kw::g_api = &api;
    kw::L.map = {8, 0x10, 0x28, 0x40, 0x54};
    kw::L.world_storage = kStorage;
    kw::L.storage_entities = kEntityMap;
    kw::L.reg_templates = kTemplates;
    kw::L.entity_layout = kLayoutAt;
    kw::L.entity_id = kIdAt;
    kw::L.entity_template = kTemplateAt;
    kw::L.template_values = kValuesAt;
    kw::L.template_value_shift = 4;
    kw::F.entities = true;

    constexpr uint32_t kBushes = 12;
    Game game(kBushes);
    g_game = &game;
    kw::g_world.store(reinterpret_cast<uintptr_t>(game.world.data()));

    uint32_t size = 0;
    const void* p = kw::template_component(1, hash_of(kFilled), &size);
    check(p == &kOwn && size == kSize, "a filled slot: the template's own value, and its size");
    p = kw::template_component(1, hash_of(kSwapped), &size);
    check(p == &kPrivate && size == kSize, "a slot with one creature's own copy of the value: that copy, as the game's programs read it");
    p = kw::template_component(1, hash_of(kEmpty), &size);
    check(!p && !size, "a slot with 0: none");
    p = kw::template_component(2, hash_of(kNotListed), &size);
    check(!p && !size, "a slot nobody filled, with an unreadable pointer in it: none, not " + hex(p));
    p = kw::template_component(1, hash_of(kNotListed), &size);
    check(!p && !size, "a slot nobody filled, with an older, readable pointer in it: none, not " + hex(p));
    p = kw::template_component(1, hash_of(kLost), &size);
    check(!p && !size, "a filled slot whose value is gone: none, not " + hex(p));
    // The bushes of 12-24: DefaultInventory is per entity only, so its "slots" are the chunk's own header and entity list.
    for (uint32_t bush = 1; bush <= kBushes; ++bush) {
        p = kw::template_component(bush, hash_of(kDynamicOnly), &size);
        check(!p && !size, "bush " + std::to_string(bush) + ", a component without a template part: none, not " + hex(p) +
                               (game_answer(hash_of(kDynamicOnly), bush) ? " (the game's own function hands out a pointer)" : ""));
    }
    p = kw::template_component(1, hash_of(kMissing), &size);
    check(!p && !size, "a component the entity doesn't have: none");
    p = kw::template_component(kBushes + 1, hash_of(kFilled), &size);
    check(!p && !size, "an entity that is gone: none");

    // a template with more values than fit into one block of the read, the one asked for last
    Game wide(1);
    wide.values.assign(300, Entry{600, {}, &kOwn});
    wide.values.push_back({kFilled, {}, &kOwn});
    put(wide.info, kValuesAt, wide.values.data());
    put(wide.info, kValuesAt + 8, uint64_t{wide.values.size()});
    g_game = &wide;
    kw::g_world.store(reinterpret_cast<uintptr_t>(wide.world.data()));
    check(kw::template_component(1, hash_of(kFilled), &size) == &kOwn, "the last of 301 listed values: found");
    // records and templates that are gone themselves
    put(wide.info, kValuesAt, g_gone);
    check(!kw::template_component(1, hash_of(kFilled), &size), "a template whose list can't be read: none");
    put(wide.info, kValuesAt, wide.values.data());
    put(wide.info, kValuesAt + 8, ~0ull);
    check(!kw::template_component(1, hash_of(kFilled), &size), "a template whose count makes no sense: none");
    put(wide.records[0], kTemplateAt, uintptr_t{0});
    check(!kw::template_component(1, hash_of(kFilled), &size), "an entity without a template: none");
    put(wide.records[0], kTemplateAt, g_gone);
    check(!kw::template_component(1, hash_of(kFilled), &size), "an entity whose template can't be read: none");
    // A component taken off an entity and put back: the game fills the slot again from place `number` of the template's
    // list, whatever component is listed there (server 0x673db8), not from the entry that names this one.
    Game again(3);
    g_game = &again;
    kw::g_world.store(reinterpret_cast<uintptr_t>(again.world.data()));
    again.fill(0, kFilled, reinterpret_cast<uintptr_t>(again.values[kFilled].value));
    p = kw::template_component(1, hash_of(kFilled), &size);
    check(p == &kOwn && size == kSize, "a component put back, its slot at another component's value: the template's own value, not " + hex(p));
    again.values[kFilled].value = reinterpret_cast<const void*>(g_gone);
    again.fill(1, kFilled, g_gone);
    const size_t logged = kw::g_log.size();
    p = kw::template_component(2, hash_of(kFilled), &size);
    check(p == &kOwn && size == kSize && kw::g_log.size() == logged, "the same where that place leads nowhere: the template's own value, and nothing in the log");
    p = kw::template_component(3, hash_of(kSwapped), &size);
    check(p == &kPrivate && size == kSize, "a creature's own copy beside them stays its own copy");
    g_game = &game;
    kw::g_world.store(reinterpret_cast<uintptr_t>(game.world.data()));

    // the guarded copy
    uint8_t bytes[kSize + 1];
    std::memset(bytes, 0xee, sizeof bytes);
    check(kw::template_read(1, hash_of(kFilled), bytes, kSize, &size) == KILN_OK && size == kSize && !std::memcmp(bytes, &kOwn, kSize) &&
              bytes[kSize] == 0xee, "a copy of the whole value");
    std::memset(bytes, 0xee, sizeof bytes);
    check(kw::template_read(1, hash_of(kFilled), bytes, 2, &size) == KILN_OK && size == kSize && bytes[1] == 2 && bytes[2] == 0xee,
          "a copy of its first two bytes, with the size of all");
    std::memset(bytes, 0xee, sizeof bytes);
    check(kw::template_read(1, hash_of(kFilled), bytes, sizeof bytes, &size) == KILN_OK && size == kSize && bytes[kSize] == 0xee,
          "into more room than it has: its own bytes, no more");
    check(kw::template_read(1, hash_of(kFilled), nullptr, 0, &size) == KILN_OK && size == kSize, "its size alone");
    check(kw::template_read(1, hash_of(kFilled), bytes, 4, nullptr) == KILN_OK, "without asking for the size");
    for (const uint16_t none : {kDynamicOnly, kNotListed, kEmpty, kLost, kMissing}) {
        std::memset(bytes, 0xee, sizeof bytes);
        check(kw::template_read(3, hash_of(none), bytes, kSize, &size) == KILN_ERR_NOT_FOUND && !size && bytes[0] == 0xee,
              "a copy where the game has no value (" + std::to_string(none) + "): not found, nothing written");
    }
    check(kw::template_read(1, hash_of(kFilled), nullptr, 4, &size) == KILN_ERR_INVALID_ARGUMENT, "a copy into nothing: refused");

    // a bad value is said once for its component, however often and on however many entities it is asked for
    for (int round = 0; round < 3; ++round)
        for (uint32_t bush = 1; bush <= kBushes; ++bush)
            for (const uint16_t t : {kFilled, kDynamicOnly, kNotListed, kEmpty, kLost, kSwapped, kMissing}) kw::template_component(bush, hash_of(t), &size);
    check(kw::g_log.size() == 1 && kw::g_log[0].find("reads as none") != std::string::npos,
          std::to_string(kw::g_log.size()) + " line(s) in the log for the one component whose value is gone");
    check(g_size_reads == 7, "kiln.types is asked for each component's size once (" + std::to_string(g_size_reads) + " for 7)");

    // the engine is asked nothing where the read isn't allowed or its places aren't known
    api.on_tick_thread = [] { return false; };
    check(!kw::template_component(1, hash_of(kFilled), &size) && kw::template_read(1, hash_of(kFilled), bytes, 4, &size) == KILN_ERR_WRONG_THREAD,
          "off the tick thread: none");
    api.on_tick_thread = [] { return true; };
    kw::L.template_values = -1;
    check(!kw::template_component(1, hash_of(kFilled), &size) && kw::template_read(1, hash_of(kFilled), bytes, 4, &size) == KILN_ERR_UNAVAILABLE,
          "a game build whose templates' lists aren't found: none, instead of whatever a slot holds");
    kw::L.template_values = kValuesAt;

    std::printf(g_failed ? "template_read_test: %d FAILED\n" : "template_read_test: all passed\n", g_failed);
    return g_failed ? 1 : 0;
}
