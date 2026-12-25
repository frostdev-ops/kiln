// SPDX-License-Identifier: MIT
// kiln.bases.client itself (client_bases.cpp) over a fake KilnApi and a client's memory: nothing runs until a mod asks,
// the bases, the one the player stands in and its chests, unknown (never "no base") where it cannot tell, and nothing
// left over from a world that was left. Linux host: no game.
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <limits>
#include <string_view>
#include <vector>

#include "client_bases.cpp"

#define CHECK(x)                                                        \
    do {                                                                \
        if (!(x)) {                                                     \
            std::fprintf(stderr, "%s:%d: %s\n", __FILE__, __LINE__, #x); \
            std::exit(1);                                               \
        }                                                               \
    } while (0)

namespace {

int lookups = 0, warnings = 0;
bool client_thread = true;
uintptr_t client_world = 0x10000;
uint32_t side_now = KILN_SIDE_CLIENT;
const KilnClientBasesApi* table = nullptr;

// application -> client host -> client -> input object -> the registry and its records
alignas(16) uint8_t app[0x40], host[0x40], client[0x40], input[0x200], registry[0x30 + 3 * 0x130];
uint32_t chest_ids[4] = {41, 0, 42, 43};

struct Constant {
    const char* name;
    int64_t value;
};
constexpr Constant kConstants[] = {
    {"clientitems/app.client_host", 8},  {"clientitems/host.client", 16},       {"clientitems/client.input", 24},
    {"bases/client.registry", 0x40},     {"bases/client.permissions", 0x80},    {"bases/client.player_pos", 0x100},
    {"bases/client.registry_permissions", 16}, {"bases/client.count", 36},      {"bases/client.records", 48},
    {"bases/client.stride", 304},        {"bases/client.chests", 0},            {"bases/client.chest_count", 8},
    {"bases/client.min", 240},           {"bases/client.max", 256},
};

KilnResult KILN_CALL fake_constant(KilnStr name, int64_t* out) {
    ++lookups;
    for (const Constant& c : kConstants)
        if (std::string_view(name.ptr, name.len) == c.name) return *out = c.value, KILN_OK;
    return KILN_ERR_NOT_FOUND;
}
bool KILN_CALL fake_feature(KilnStr) { return true; }
uint32_t KILN_CALL fake_side() { return side_now; }
bool KILN_CALL fake_on_thread(uint32_t) { return client_thread; }
uintptr_t KILN_CALL fake_world(uint32_t) { return client_world; }
void KILN_CALL fake_log(KilnOwner, int level, KilnStr) { warnings += level == KILN_LOG_WARN; }
KilnResult KILN_CALL fake_register(KilnOwner, KilnStr, const void* t) {
    table = static_cast<const KilnClientBasesApi*>(t);
    return KILN_OK;
}

template <class T>
void put(uint8_t* base, size_t at, T v) {
    std::memcpy(base + at, &v, sizeof v);
}

void record(uint32_t i, float lo, float hi, uint64_t chests) {
    const size_t at = 0x30 + i * 0x130;
    put(registry, at, reinterpret_cast<uintptr_t>(chest_ids));
    put(registry, at + 8, chests);
    for (int a = 0; a < 3; ++a) put(registry, at + 240 + 4 * a, lo), put(registry, at + 256 + 4 * a, hi);
}

void stand(double at) {
    for (int a = 0; a < 3; ++a) put(input, 0x100 + 8 * a, static_cast<int64_t>(at * 4294967296.0));
}

}  // namespace

int main() {
    namespace hook = kiln::gate::functions::ui::commandLoop;
    static KilnApi api{};
    api.size = sizeof api;
    api.constant = &fake_constant;
    api.feature = &fake_feature;
    api.side = &fake_side;
    api.on_world_thread = &fake_on_thread;
    api.world = &fake_world;
    api.log = &fake_log;
    api.register_service = &fake_register;

    put(app, 8, reinterpret_cast<uintptr_t>(host));
    put(host, 16, reinterpret_cast<uintptr_t>(client));
    put(client, 24, reinterpret_cast<uintptr_t>(input));
    put(input, 0x40, reinterpret_cast<uintptr_t>(registry));
    put(registry, 16, reinterpret_cast<uintptr_t>(input) + 0x80);
    put(registry, 36, uint32_t{2});
    record(0, 10, 20, 4);
    record(1, 100, 200, 0);
    stand(15);

    // loading Kiln publishes the table and hooks nothing
    CHECK(client_bases::publish(&api, 3) == KILN_OK && table != nullptr);
    CHECK(hook::hooks == 0 && warnings == 0);

    KilnClientBase out[3] = {};
    out[0].size = sizeof(KilnClientBase);
    uint32_t n = 9, ids[8] = {};
    CHECK(table->list(out, 3, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    client_thread = false;
    CHECK(table->list(out, 3, &n) == KILN_ERR_WRONG_THREAD && n == 0 && hook::hooks == 0);
    client_thread = true;

    // the first call hooks, once, and answers unknown until a frame has handed the application over
    CHECK(table->list(out, 3, &n) == KILN_ERR_NOT_FOUND && n == 0 && hook::hooks == 1);
    hook::callback({app});
    CHECK(table->list(out, 3, &n) == KILN_OK && n == 2 && hook::hooks == 1);
    CHECK(out[0].standing == 1 && out[1].standing == 0);
    CHECK(out[0].min[0] == 10 && out[0].max[2] == 20 && out[0].chest_count == 4 && out[1].chest_count == 0);
    CHECK(table->chests(0, ids, 8, &n) == KILN_OK && n == 3 && ids[0] == 41 && ids[1] == 42 && ids[2] == 43);
    CHECK(table->chests(0, ids, 1, &n) == KILN_ERR_BUFFER_TOO_SMALL && n == 3);
    CHECK(table->chests(1, ids, 8, &n) == KILN_OK && n == 0);
    CHECK(table->chests(2, ids, 8, &n) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(table->list(out, 1, &n) == KILN_ERR_BUFFER_TOO_SMALL && n == 2);

    stand(50);  // between the bases
    CHECK(table->list(out, 3, &n) == KILN_OK && !out[0].standing && !out[1].standing);
    put(registry, 36, uint32_t{0});
    CHECK(table->list(out, 3, &n) == KILN_OK && n == 0);  // known: the client knows no base
    put(registry, 36, uint32_t{2});

    // leaving the world: no client world, then a client without its registry: unknown both times, and quietly
    client_world = 0;
    CHECK(table->list(out, 3, &n) == KILN_ERR_NOT_FOUND && n == 0);
    client_world = 0x20000;
    put(input, 0x40, uintptr_t{0});
    CHECK(table->list(out, 3, &n) == KILN_ERR_NOT_FOUND && n == 0);
    put(client, 24, uintptr_t{0});
    CHECK(table->chests(0, ids, 8, &n) == KILN_ERR_NOT_FOUND && n == 0);
    CHECK(warnings == 0);
    put(client, 24, reinterpret_cast<uintptr_t>(input));
    put(input, 0x40, reinterpret_cast<uintptr_t>(registry));

    // memory that is not what was measured: unknown, one line in the log
    put(registry, 16, uintptr_t{1});
    CHECK(table->list(out, 3, &n) == KILN_ERR_NOT_FOUND && n == 0);
    CHECK(table->list(out, 3, &n) == KILN_ERR_NOT_FOUND && warnings == 1);
    put(registry, 16, reinterpret_cast<uintptr_t>(input) + 0x80);
    put(registry, 36, uint32_t{5000});
    CHECK(table->list(out, 3, &n) == KILN_ERR_NOT_FOUND);
    put(registry, 36, uint32_t{2});
    record(0, 30, 20, 0);  // a box inside out: that record is no base, and the others stay known, in the order of the list
    record(1, 100, 200, 4);
    stand(150);
    CHECK(table->list(out, 3, &n) == KILN_OK && n == 1 && out[0].min[0] == 100 && out[0].standing == 1);
    CHECK(table->chests(0, ids, 8, &n) == KILN_OK && n == 3 && ids[0] == 41);
    CHECK(table->chests(1, ids, 8, &n) == KILN_ERR_INVALID_ARGUMENT);
    record(1, std::numeric_limits<float>::quiet_NaN(), 200, 4);  // no record has a box: unknown, not "no base"
    CHECK(table->list(out, 3, &n) == KILN_ERR_NOT_FOUND && n == 0);

    // a dedicated server answers unavailable
    side_now = 0;
    CHECK(client_bases::publish(&api, 3) == KILN_OK);
    std::puts("client_bases_test: ok");
    return 0;
}
