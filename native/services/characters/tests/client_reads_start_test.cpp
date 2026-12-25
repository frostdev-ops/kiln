// SPDX-License-Identifier: MIT
// When the two client reads begin (local_character.cpp, client_players.cpp as they are built, on a fake core and Gate): the
// game's main menu is not hooked and no client step is followed before somebody reads them, once is enough, and what a read
// answers from one client world to the next.
#include <windows.h>  // core/tests/stubs/windows.h

#define __try try
#define __except(x) catch (...)

#include "../client_players.cpp"
#include "../local_character.cpp"

#include <cstdio>
#include <string>
#include <thread>
#include <vector>

static int g_fail = 0, g_checks = 0;
#define CHECK(cond)                                                     \
    do {                                                                \
        ++g_checks;                                                     \
        if (!(cond)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++g_fail;                                                   \
        }                                                               \
    } while (0)

namespace fake {
int hooks = 0, ticks = 0;
KilnGameFuncFn menu = nullptr;
KilnTickFn post = nullptr;
KilnSessionInfo now{};  // the worlds there are

// the game's objects, laid out as this test says (constant() below)
struct Roster {
    struct Slot {
        uint32_t entity = 0, pad = 0;
        uint64_t account = 0;
    } slot[client_players::kSlots];
} roster;
struct Record {
    uint32_t entity = 0;
    float at[3] = {};
    const char* text = nullptr;
    uint64_t len = 0;
} record[2];
struct Ui {
    const Record* data = record;
    uint64_t count = 0;
    uint32_t local = 1;
} ui;

std::string text(KilnStr s) { return {s.ptr, s.len}; }

KilnResult KILN_CALL constant(KilnStr name, int64_t* out) {
    static const struct {
        const char* name;
        int64_t value;
    } k[] = {{"players/list.data", offsetof(Ui, data)},
             {"players/list.count", offsetof(Ui, count)},
             {"players/list.local", offsetof(Ui, local)},
             {"players/list.stride", sizeof(Record)},
             {"players/list.name", offsetof(Record, text)},
             {"players/list.position", offsetof(Record, at)},
             {"players/roster.stride", sizeof(Roster::Slot)},
             {"players/roster.bytes", sizeof(Roster)},
             {"players/roster.account", offsetof(Roster::Slot, account)}};
    for (const auto& c : k)
        if (text(name) == c.name) return *out = c.value, KILN_OK;
    *out = 8;  // the menu's layout: any number will do, nothing here reads a selection
    return KILN_OK;
}
bool KILN_CALL feature(KilnStr) { return true; }
void KILN_CALL log(KilnOwner, int32_t, KilnStr) {}
uintptr_t KILN_CALL world(uint32_t kind) { return now.worlds[kind]; }
uintptr_t KILN_CALL singleton(uintptr_t world, KilnStr name) {
    if (!world) return 0;
    return text(name) == "BasicPlayerInfos" ? reinterpret_cast<uintptr_t>(&roster) : reinterpret_cast<uintptr_t>(&ui);
}
KilnResult KILN_CALL session(KilnSessionInfo* out) { return *out = now, KILN_OK; }
KilnResult KILN_CALL subscribe_world_tick(KilnOwner, uint32_t kind, int32_t phase, KilnTickFn fn, void*, KilnHandle* out) {
    CHECK(kind == KILN_WORLD_CLIENT && phase == KILN_TICK_POST);
    ++ticks;
    post = fn;
    return *out = 7, KILN_OK;
}
KilnResult KILN_CALL client_state(KilnClientState* out) {
    out->session = now.worlds[KILN_WORLD_CLIENT] ? KILN_SESSION_REMOTE : KILN_SESSION_NONE;
    out->client_session = now.sessions[KILN_WORLD_CLIENT];
    return KILN_OK;
}
uint32_t KILN_CALL state(uint32_t) { return KILN_GF_STATE_RESOLVED; }
KilnResult KILN_CALL subscribe(KilnOwner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn fn, void*, KilnHandle* out) {
    CHECK(desc->func_id == kiln::gate::functions::emf::pregameState::kStableId && desc->phase == KILN_GF_PHASE_BEFORE);
    ++hooks;
    menu = fn;
    return *out = 9, KILN_OK;
}
KilnResult KILN_CALL unsubscribe(KilnHandle) { return KILN_OK; }

KilnGateFunctionsApi gate{};
KilnClientApi client{};
const void* KILN_CALL service(KilnStr name, uint32_t) {
    if (text(name) == KILN_GATE_FUNCTIONS_SERVICE) return &gate;
    return text(name) == KILN_CLIENT_SERVICE ? &client : nullptr;
}

KilnApi api() {
    gate.header = {sizeof gate, KILN_GATE_FUNCTIONS_VERSION};
    gate.state = &state;
    gate.subscribe = &subscribe;
    gate.unsubscribe = &unsubscribe;
    client.header = {sizeof client, KILN_CLIENT_VERSION};
    client.state = &client_state;
    KilnApi a{};
    a.size = sizeof a;
    a.abi_version = KILN_ABI_VERSION;
    a.feature = &feature;
    a.constant = &constant;
    a.log = &log;
    a.service = &service;
    a.world = &world;
    a.singleton = &singleton;
    a.session = &session;
    a.subscribe_world_tick = &subscribe_world_tick;
    return a;
}

// another client world (0: none), at an address of its own unless one is given
void enter(uint32_t number, uintptr_t at = 0) {
    now.size = sizeof now;
    now.worlds[KILN_WORLD_CLIENT] = number ? (at ? at : 0x1000u + number) : 0;
    if (number) now.sessions[KILN_WORLD_CLIENT] = number;
}
void step() { post(nullptr, nullptr); }
}  // namespace fake

int main() {
    static const KilnApi api = fake::api();
    local_characters::initialize(&api, 1);
    client_players::initialize(&api, 1);
    CHECK(fake::hooks == 0);  // nobody reads the character: the main menu's function stays the game's own
    CHECK(fake::ticks == 0);  // nobody reads the players: no work at any client step

    // Kiln.Host's word, or a first call, whoever comes first and from any thread: one hook, one subscription
    std::vector<std::thread> askers;
    for (int i = 0; i < 8; ++i)
        askers.emplace_back([i] {
            if (i % 2) local_characters::demand();
            if (i % 2) client_players::demand();
            KilnCharacterLocal me{};
            me.size = sizeof me;
            uint32_t n = 0;
            (void)local_characters::local(&me);
            (void)client_players::read(nullptr, 0, &n);
        });
    for (auto& t : askers) t.join();
    CHECK(fake::hooks == 1 && fake::menu);
    CHECK(fake::ticks == 1 && fake::post);
    KilnCharacterLocal me{};
    me.size = sizeof me;
    CHECK(local_characters::local(&me) == KILN_ERR_NOT_FOUND);  // the main menu
    if (!fake::post) return 1;

    KilnClientPlayer out[KILN_CLIENT_PLAYERS_MAX]{};
    out[0].size = sizeof out[0];
    uint32_t count = 0;
    const auto read = [&] { return client_players::read(out, KILN_CLIENT_PLAYERS_MAX, &count); };
    const auto name = [&](uint32_t i) { return std::string(out[i].name, out[i].name_len); };
    CHECK(read() == KILN_ERR_NOT_FOUND && count == 0);  // the main menu

    // a world with the local player and a friend beside it
    fake::roster.slot[0] = {1, 0, 101};
    fake::roster.slot[1] = {3, 0, 103};
    fake::record[0] = {1, {1, 2, 3}, "Aelin", 5};
    fake::record[1] = {3, {4, 5, 6}, "Bren", 4};
    fake::ui.count = 2;
    fake::enter(1);
    CHECK(read() == KILN_ERR_NOT_FOUND);  // no step yet
    fake::step();
    CHECK(read() == KILN_OK && count == 2 && name(1) == "Bren" && (out[1].flags & KILN_CLIENT_PLAYER_LOADED));

    // the next world before its first step: never the players of the world before, also when it lies at the same address
    fake::enter(2);
    CHECK(read() == KILN_ERR_NOT_FOUND && count == 0);
    fake::step();
    CHECK(read() == KILN_OK && count == 2);
    fake::enter(3, 0x1002);
    CHECK(read() == KILN_ERR_NOT_FOUND);
    fake::ui.count = 0;  // nobody loaded yet: and no name from the world before
    fake::step();
    CHECK(read() == KILN_OK && count == 2 && name(1).empty());

    // the friend was near and walked away: the name stays; the same account back as another character far away: it goes
    fake::ui.count = 2;
    fake::step();
    fake::ui.count = 0;
    fake::step();
    CHECK(read() == KILN_OK && name(1) == "Bren" && !(out[1].flags & KILN_CLIENT_PLAYER_LOADED));
    fake::roster.slot[1].entity = 8;
    fake::step();
    CHECK(read() == KILN_OK && out[1].entity == 8 && name(1).empty());

    fake::enter(0);  // back in the main menu
    CHECK(read() == KILN_ERR_NOT_FOUND);

    std::printf("client_reads_start_test: %d checks, %d failed\n", g_checks, g_fail);
    return g_fail ? 1 : 0;
}
