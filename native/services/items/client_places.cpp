// SPDX-License-Identifier: MIT
// gate: binder localPlayer (the player's graves and the flame altars from the client's own lists, copied when a mod asks; reads only)
// kiln.places.client (kiln_client_places.h): the player's graves and the flame altars, read from the lists the game's
// client keeps for its map (client_places_core.h; feature places.client, sigdb/symbols/client.d/client-places.json). The
// lists are the ones GreeneyeDS's Embervale Teleport and Town Portals read (MIT, Copyright (c) 2026 Greeneye0).
//
// Nothing is hooked, followed or kept: a call looks the client world's G38UiPlayData up and reads it.
#include <windows.h>

#include <atomic>
#include <cstring>
#include <vector>

#include "client_places.h"
#include "client_places_core.h"
#include "services/kiln_client_places.h"

namespace client_places {
namespace {

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
Layout g_layout;
bool g_known = false;  // set once at the start: a game client on a measured build
int64_t g_quest_at = -1;  // where G38UiPlayData keeps the tracked quest; -1: not measured (its own sigdb feature)
std::atomic<bool> g_told{false};

void warn(const char* text) {
    if (g_api && g_api->log) g_api->log(g_owner, KILN_LOG_WARN, KilnStr{text, std::strlen(text)});
}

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

using Collect = Found (*)(const Layout&, uintptr_t, bool (*)(void*, uintptr_t, size_t), std::vector<Place>*);

KilnResult read(Collect collect, KilnClientPlace* out, uint32_t capacity, uint32_t* count) {
    if (!count || (capacity && (!out || out[0].size < sizeof(KilnClientPlace)))) return KILN_ERR_INVALID_ARGUMENT;
    *count = 0;
    if (!g_api || !g_known) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_world_thread(KILN_WORLD_CLIENT)) return KILN_ERR_WRONG_THREAD;
    const uintptr_t world = g_api->world(KILN_WORLD_CLIENT);
    if (!world) return KILN_ERR_NOT_FOUND;
    std::vector<Place> places;
    const Found f = collect(g_layout, g_api->singleton(world, KilnStr{"G38UiPlayData", 13}), guarded_read, &places);
    if (f == Found::Bad && !g_told.exchange(true))
        warn("items: places: the client's map lists are not as this game build was measured: unknown");
    if (f != Found::Ok) return KILN_ERR_NOT_FOUND;
    *count = static_cast<uint32_t>(places.size());
    const uint32_t stride = capacity ? out[0].size : 0;
    auto* at = reinterpret_cast<unsigned char*>(out);
    for (uint32_t i = 0; i < *count && i < capacity; ++i, at += stride) {
        const Place& p = places[i];
        KilnClientPlace r{};
        r.size = stride;
        r.entity = p.entity;
        r.flags = p.preferred ? uint32_t{KILN_CLIENT_PLACE_PREFERRED_SPAWN} : 0u;
        r.x = p.x, r.y = p.y, r.z = p.z;
        std::memcpy(at, &r, sizeof r);
    }
    return *count <= capacity ? KILN_OK : KILN_ERR_BUFFER_TOO_SMALL;
}

KilnResult KILN_CALL t_graves(KilnClientPlace* out, uint32_t capacity, uint32_t* count) {
    return read(&graves<bool (*)(void*, uintptr_t, size_t)>, out, capacity, count);
}

KilnResult KILN_CALL t_altars(KilnClientPlace* out, uint32_t capacity, uint32_t* count) {
    return read(&altars<bool (*)(void*, uintptr_t, size_t)>, out, capacity, count);
}

KilnResult KILN_CALL t_tracked_quest(uint32_t* quest) {
    if (!quest) return KILN_ERR_INVALID_ARGUMENT;
    *quest = 0;
    if (!g_api || g_quest_at < 0) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_world_thread(KILN_WORLD_CLIENT)) return KILN_ERR_WRONG_THREAD;
    const uintptr_t world = g_api->world(KILN_WORLD_CLIENT);
    const uintptr_t ui = world ? g_api->singleton(world, KilnStr{"G38UiPlayData", 13}) : 0;
    uint32_t id = 0;
    if (!ui || !guarded_read(&id, ui + static_cast<uintptr_t>(g_quest_at), sizeof id)) return KILN_ERR_NOT_FOUND;
    *quest = id;
    return KILN_OK;
}

const KilnClientPlacesApi kTable = {{sizeof(KilnClientPlacesApi), KILN_CLIENT_PLACES_VERSION}, &t_graves, &t_altars, &t_tracked_quest};

bool cst(const char* name, int64_t* out) {
    return g_api->constant && g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK;
}

}  // namespace

static_assert(sizeof(KilnClientPlace) == 40, "KilnClientPlace (ClientPlacesNative.cs)");

KilnResult publish(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    static constexpr char kFeature[] = "places.client";
    if (api->side() == KILN_SIDE_CLIENT && api->feature && api->feature(KilnStr{kFeature, sizeof kFeature - 1})) {
        Layout l;
        const bool found =
            cst("places/client.graves", &l.graves) && cst("places/client.altars", &l.altars) &&
            cst("places/client.grave_stride", &l.grave_stride) && cst("places/client.grave_position", &l.grave_position) &&
            cst("places/client.base_stride", &l.base_stride) && cst("places/client.base_altars", &l.base_altars) &&
            cst("places/client.base_altar_count", &l.base_altar_count) &&
            cst("places/client.altar_stride", &l.altar_stride) && cst("places/client.altar_entity", &l.altar_entity) &&
            cst("places/client.altar_position", &l.altar_position) &&
            cst("places/client.altar_preferred", &l.altar_preferred) && l.complete();
        if (found && api->world && api->singleton && api->on_world_thread) {
            g_layout = l;
            g_known = true;
        } else {
            warn("items: places: the client's map lists are not readable on this build: a mod reads them as unknown");
        }
    }
    static constexpr char kQuestFeature[] = "places.client.quest";
    int64_t quest = -1;
    g_quest_at = -1;
    if (api->side() == KILN_SIDE_CLIENT && api->feature && api->world && api->singleton && api->on_world_thread &&
        api->feature(KilnStr{kQuestFeature, sizeof kQuestFeature - 1}) && cst("places/client.tracked_quest", &quest) && quest > 0 &&
        quest < 0x1000000)
        g_quest_at = quest;
    return api->register_service(owner, KilnStr{KILN_CLIENT_PLACES_SERVICE, sizeof(KILN_CLIENT_PLACES_SERVICE) - 1}, &kTable);
}

}  // namespace client_places
