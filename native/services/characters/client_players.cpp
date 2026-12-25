// SPDX-License-Identifier: MIT
// gate: binder playerState (the players a game client knows of, read for mods: BasicPlayerInfos and the play HUD's player list)
// kiln.characters on a game client: the players the client knows of (kiln_characters.h, `client_players`, since 1.0). The
// game fills its player list during the client world's step, so it is copied at that step's end, on its thread, and any
// thread reads the copy. The steps are followed only once somebody reads the list: Kiln.Host says at the start that an
// installed mod does (client_reads_internal.h), a native mod's first call counts too. Read only (client_players_core.h;
// sigdb feature characters.client_players).
#include <windows.h>

#include <cstddef>
#include <cstring>
#include <mutex>

#include "../start_once.h"
#include "client_players.h"
#include "client_players_core.h"

namespace client_players {
namespace {

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
Layout g_layout;
bool g_known = false;  // this build's list can be read; set once at the start
kiln::StartOnce g_follow;
std::mutex g_mutex;
Snapshot g_last;
uint32_t g_last_world = 0;   // the client world g_last is of (client_world); 0: nothing read
uint32_t g_names_world = 0;  // the client world's thread's
Names g_names;               // the client world's thread's

bool cst(const char* name, int64_t* out) { return g_api->constant && g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK; }

// SEH-guarded (no objects with destructors in here, as __try requires).
bool guarded_read(void* to, uintptr_t from, size_t n) {
    if (from < 0x10000) return false;
    __try {
        std::memcpy(to, reinterpret_cast<const void*>(from), n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// The client world there is now: its number since the game's start, 0 without one. (An address can come back.)
uint32_t client_world(uintptr_t* world) {
    KilnSessionInfo info{};
    info.size = sizeof info;
    if (g_api->session(&info) != KILN_OK || !info.worlds[KILN_WORLD_CLIENT]) return 0;
    if (world) *world = info.worlds[KILN_WORLD_CLIENT];
    return info.sessions[KILN_WORLD_CLIENT];
}

void KILN_CALL on_client_post(const KilnTickInfo*, void*) {
    uintptr_t world = 0;
    const uint32_t number = client_world(&world);
    if (number != g_names_world) g_names_world = number, g_names.clear();
    Snapshot now;
    const bool read = world && collect(g_layout, g_api->singleton(world, KilnStr{"G38UiPlayData", 13}),
                                       g_api->singleton(world, KilnStr{"BasicPlayerInfos", 16}), guarded_read, &now);
    if (read) g_names.apply(&now);
    const std::lock_guard lock(g_mutex);
    g_last_world = read ? number : 0;
    g_last = now;
}

bool follow() {
    return g_known && g_follow.run([] {
        KilnHandle tick = 0;
        const bool on = g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_POST, &on_client_post, nullptr,
                                                    &tick) == KILN_OK;
        static const char kOn[] = "characters: a mod reads the other players: the client's player list is followed";
        static const char kOff[] = "characters: the client world's steps cannot be followed; a mod reads no other players";
        if (g_api->log) g_api->log(g_owner, on ? KILN_LOG_INFO : KILN_LOG_WARN, on ? KilnStr{kOn, sizeof kOn - 1} : KilnStr{kOff, sizeof kOff - 1});
        return on;
    });
}

}  // namespace

void initialize(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    // a server, or a build not measured
    if (!api->feature || !api->feature(KilnStr{"characters.client_players", 25})) return;
    Layout l;
    const bool found = cst("players/list.data", &l.list) && cst("players/list.count", &l.count) &&
                       cst("players/list.stride", &l.stride) && cst("players/list.name", &l.name) &&
                       cst("players/list.position", &l.position) && cst("players/list.local", &l.local) &&
                       cst("players/roster.stride", &l.info_stride) && cst("players/roster.bytes", &l.info_bytes) &&
                       cst("players/roster.account", &l.info_account) && l.complete();
    const bool has_world = api->size >= offsetof(KilnApi, session) + sizeof(api->session) && api->session &&
                           api->singleton && api->subscribe_world_tick;
    if (found && has_world) {
        g_layout = l;
        g_known = true;
    } else if (api->log) {
        static const char kText[] = "characters: the client's player list is not readable on this build; a mod reads no other players";
        api->log(g_owner, KILN_LOG_WARN, KilnStr{kText, sizeof kText - 1});
    }
}

static_assert(sizeof(KilnClientPlayer) == 168 && offsetof(KilnClientPlayer, name) == 40, "KilnClientPlayer (Client.Players.cs)");
static_assert(offsetof(KilnCharactersApi, client_players) == 64, "client_players (Client.Players.cs)");
static_assert(sizeof(KilnClientPlayer::name) == kNameCap && KILN_CLIENT_PLAYERS_MAX == kSlots);

void demand() { follow(); }

KilnResult KILN_CALL read(KilnClientPlayer* out, uint32_t capacity, uint32_t* count) {
    if (!count || (capacity && !out)) return KILN_ERR_INVALID_ARGUMENT;
    if (capacity && out[0].size < sizeof(KilnClientPlayer)) return KILN_ERR_INVALID_ARGUMENT;
    *count = 0;
    if (!follow()) return KILN_ERR_UNAVAILABLE;
    const uint32_t stride = capacity ? out[0].size : 0;
    const std::lock_guard lock(g_mutex);
    // no client world (the main menu, loading), or no step of it yet: never the list of the world before
    if (!g_last_world || g_last_world != client_world(nullptr)) return KILN_ERR_NOT_FOUND;
    *count = g_last.count;
    auto* at = reinterpret_cast<unsigned char*>(out);
    for (uint32_t i = 0; i < g_last.count && i < capacity; ++i, at += stride) {
        const Player& p = g_last.player[i];
        KilnClientPlayer r{};
        r.size = stride;
        r.entity = p.entity;
        r.flags = (p.loaded ? KILN_CLIENT_PLAYER_LOADED : 0u) | (p.local ? KILN_CLIENT_PLAYER_LOCAL : 0u);
        r.name_len = p.name_len;
        r.x = p.x, r.y = p.y, r.z = p.z;
        std::memcpy(r.name, p.name, sizeof r.name);
        std::memcpy(at, &r, sizeof r);
    }
    return KILN_OK;
}

}  // namespace client_players
