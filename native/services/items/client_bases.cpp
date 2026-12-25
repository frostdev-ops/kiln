// SPDX-License-Identifier: MIT
// kiln.bases.client (kiln_client_bases.h): the bases a game client knows, read from its own memory when a mod asks
// (client_bases_core.h; feature bases.client, sigdb/symbols/client.d/client-bases.json). The read is GreeneyeDS's Find's
// and Quick Deposit's (MIT, Copyright (c) 2026 Greeneye0).
//
// Idle until a mod asks: no hook, no lookup of the application. The first call watches the UI command loop, the one place
// that hands over the application object; the client's input object hangs off it (app -> client host -> client -> input,
// the chain kiln.items' client side walks too).
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstring>
#include <vector>

#include "../start_once.h"
#include "client_bases.h"
#include "client_bases_core.h"
#include "game_functions/ui.g.h"
#include "services/kiln_client_bases.h"

namespace client_bases {
namespace {

namespace gf = kiln::gate::functions;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
Layout g_layout;
int64_t g_client_host = 0, g_host_client = 0, g_client_input = 0;
bool g_known = false;  // set once at the start: a game client on a measured build
kiln::StartOnce g_watch;
std::atomic<uintptr_t> g_app{0};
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

bool watch() {
    return g_watch.run([] {
        gf::bind_from(g_api);
        auto sub = gf::ui::commandLoop::before(
            g_owner,
            [](const gf::ui::commandLoop::BeforeEvent& ev) {
                g_app.store(reinterpret_cast<uintptr_t>(ev.application), std::memory_order_release);
            },
            0);
        if (!sub) {
            warn("items: bases: the UI command loop cannot be watched: a client's bases stay unknown");
            return false;
        }
        (void)sub.detach();  // for the process's life: revoked with the owner
        return true;
    });
}

// The client's input object, 0 when the client has none now (or no frame has run since the first call).
uintptr_t input_object() {
    const uintptr_t app = g_app.load(std::memory_order_acquire);
    uintptr_t host = 0, client = 0, input = 0;
    if (!app || !guarded_read(&host, app + static_cast<uintptr_t>(g_client_host), sizeof host) || !host ||
        !guarded_read(&client, host + static_cast<uintptr_t>(g_host_client), sizeof client) || !client ||
        !guarded_read(&input, client + static_cast<uintptr_t>(g_client_input), sizeof input))
        return 0;
    return input;
}

KilnResult gate() {
    if (!g_api || !g_known) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_world_thread(KILN_WORLD_CLIENT)) return KILN_ERR_WRONG_THREAD;
    if (!watch()) return KILN_ERR_UNAVAILABLE;
    return g_api->world(KILN_WORLD_CLIENT) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

KilnResult unknown(Found f) {
    if (f == Found::Bad && !g_told.exchange(true))
        warn("items: bases: the client's base list is not as this game build was measured: unknown");
    return KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL t_list(KilnClientBase* out, uint32_t capacity, uint32_t* count) {
    if (!count || (capacity && (!out || out[0].size < sizeof(KilnClientBase)))) return KILN_ERR_INVALID_ARGUMENT;
    *count = 0;
    if (const KilnResult r = gate(); r != KILN_OK) return r;
    std::vector<Base> bases;
    if (const Found f = collect(g_layout, input_object(), guarded_read, &bases); f != Found::Ok) return unknown(f);
    *count = static_cast<uint32_t>(bases.size());
    const uint32_t stride = capacity ? out[0].size : 0;
    auto* at = reinterpret_cast<unsigned char*>(out);
    for (uint32_t i = 0; i < *count && i < capacity; ++i, at += stride) {
        const Base& b = bases[i];
        KilnClientBase r{};
        r.size = stride;
        std::memcpy(r.min, b.min, sizeof r.min);
        std::memcpy(r.max, b.max, sizeof r.max);
        r.chest_count = b.chest_count;
        r.standing = b.standing;
        std::memcpy(at, &r, sizeof r);
    }
    return *count <= capacity ? KILN_OK : KILN_ERR_BUFFER_TOO_SMALL;
}

KilnResult KILN_CALL t_chests(uint32_t index, uint32_t* out, uint32_t capacity, uint32_t* count) {
    if (!count || (capacity && !out)) return KILN_ERR_INVALID_ARGUMENT;
    *count = 0;
    if (const KilnResult r = gate(); r != KILN_OK) return r;
    uintptr_t registry = 0;
    uint32_t total = 0;
    float pos[3] = {};
    if (const Found f = open(g_layout, input_object(), guarded_read, &registry, &total, pos); f != Found::Ok) return unknown(f);
    if (index >= total) return KILN_ERR_INVALID_ARGUMENT;
    Base base;
    std::vector<uint32_t> ids;
    if (const Found f = record(g_layout, registry, index, pos, guarded_read, &base); f != Found::Ok) return unknown(f);
    if (!chests(base, guarded_read, &ids)) return unknown(Found::Bad);
    *count = static_cast<uint32_t>(ids.size());
    if (const size_t n = std::min<size_t>(ids.size(), capacity)) std::memcpy(out, ids.data(), n * sizeof *out);
    return *count <= capacity ? KILN_OK : KILN_ERR_BUFFER_TOO_SMALL;
}

const KilnClientBasesApi kTable = {{sizeof(KilnClientBasesApi), KILN_CLIENT_BASES_VERSION}, &t_list, &t_chests};

bool cst(const char* name, int64_t* out) {
    return g_api->constant && g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK;
}

}  // namespace

static_assert(sizeof(KilnClientBase) == 36, "KilnClientBase (ClientBases.cs)");

KilnResult publish(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    static constexpr char kFeature[] = "bases.client";
    if (api->side() == KILN_SIDE_CLIENT && api->feature && api->feature(KilnStr{kFeature, sizeof kFeature - 1})) {
        Layout l;
        const bool found =
            cst("clientitems/app.client_host", &g_client_host) && cst("clientitems/host.client", &g_host_client) &&
            cst("clientitems/client.input", &g_client_input) && cst("bases/client.registry", &l.registry) &&
            cst("bases/client.permissions", &l.permissions) && cst("bases/client.player_pos", &l.player_pos) &&
            cst("bases/client.registry_permissions", &l.registry_permissions) && cst("bases/client.count", &l.count) &&
            cst("bases/client.records", &l.records) && cst("bases/client.stride", &l.stride) &&
            cst("bases/client.chests", &l.chests) && cst("bases/client.chest_count", &l.chest_count) &&
            cst("bases/client.min", &l.min) && cst("bases/client.max", &l.max) && l.complete();
        if (found) {
            g_layout = l;
            g_known = true;
        } else {
            warn("items: bases: the client's base list is not readable on this build: a mod reads it as unknown");
        }
    }
    return api->register_service(owner, KilnStr{KILN_CLIENT_BASES_SERVICE, sizeof(KILN_CLIENT_BASES_SERVICE) - 1}, &kTable);
}

}  // namespace client_bases
