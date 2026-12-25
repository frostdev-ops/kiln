// SPDX-License-Identifier: MIT
// gate: binder playerState (the players a game client knows of, read for mods: BasicPlayerInfos and the play HUD's player list)
// kiln.characters on a game client: the players the client knows of (kiln_characters.h, `client_players`, since 1.0). The
// game fills its player list during the client world's step, so it is copied at that step's end, on its thread, and any
// thread reads the copy. Read only (client_players_core.h; sigdb feature characters.client_players).
#include <windows.h>

#include <cstddef>
#include <cstring>
#include <mutex>

#include "client_players.h"
#include "client_players_core.h"

namespace client_players {
namespace {

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
Layout g_layout;
bool g_on = false;
std::mutex g_mutex;
Snapshot g_last;
bool g_have = false;
uintptr_t g_world = 0;  // the client world's thread's
Names g_names;          // the client world's thread's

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

void KILN_CALL on_client_post(const KilnTickInfo*, void*) {
    const uintptr_t world = g_api->world(KILN_WORLD_CLIENT);
    if (world != g_world) g_world = world, g_names.clear();
    Snapshot now;
    const bool read = world && collect(g_layout, g_api->singleton(world, KilnStr{"G38UiPlayData", 13}),
                                       g_api->singleton(world, KilnStr{"BasicPlayerInfos", 16}), guarded_read, &now);
    if (read) g_names.apply(&now);
    const std::lock_guard lock(g_mutex);
    g_have = read;
    g_last = now;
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
    const bool has_world = api->size >= offsetof(KilnApi, subscribe_world_tick) + sizeof(api->subscribe_world_tick) &&
                           api->world && api->singleton && api->subscribe_world_tick;
    KilnHandle tick = 0;
    if (found && has_world) {
        g_layout = l;
        g_on = api->subscribe_world_tick(owner, KILN_WORLD_CLIENT, KILN_TICK_POST, &on_client_post, nullptr, &tick) == KILN_OK;
    }
    if (!g_on && api->log) {
        static const char kText[] = "characters: the client's player list is not readable on this build; a mod reads no other players";
        api->log(g_owner, KILN_LOG_WARN, KilnStr{kText, sizeof kText - 1});
    }
}

static_assert(sizeof(KilnClientPlayer) == 168 && offsetof(KilnClientPlayer, name) == 40, "KilnClientPlayer (Client.Players.cs)");
static_assert(offsetof(KilnCharactersApi, client_players) == 64, "client_players (Client.Players.cs)");
static_assert(sizeof(KilnClientPlayer::name) == kNameCap && KILN_CLIENT_PLAYERS_MAX == kSlots);

KilnResult KILN_CALL read(KilnClientPlayer* out, uint32_t capacity, uint32_t* count) {
    if (!count || (capacity && !out)) return KILN_ERR_INVALID_ARGUMENT;
    if (capacity && out[0].size < sizeof(KilnClientPlayer)) return KILN_ERR_INVALID_ARGUMENT;
    *count = 0;
    if (!g_on) return KILN_ERR_UNAVAILABLE;
    const uint32_t stride = capacity ? out[0].size : 0;
    const std::lock_guard lock(g_mutex);
    // no client world (the main menu, loading), or no step of it yet
    if (!g_have || g_api->world(KILN_WORLD_CLIENT) == 0) return KILN_ERR_NOT_FOUND;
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
