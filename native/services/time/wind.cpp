// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.wind: reads of the server world's WeatherSystem and calls of the game's weather sampler;
// no writes, nothing the game or a player sees changes)
// kiln.wind (since 0.2.0-dev.33.34): the cloud drift, the weather at a place, and Kiln's own wind number
// (native/core/abi/services/kiln_wind.h; docs/re/wind.md). In kiln-time.dll beside kiln.time, with a table of its own.
//
// The drift is copied at the end of each server weather update (WeatherUpdateLayers, on the tick thread, after the game's
// roll and after kiln.time's requests), so any thread can read it. The weather at a place is the game's own sampler
// (weather.sampleAt, the one its fires and wet players ask), on the tick thread when a mod asks.
#include <windows.h>

#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <mutex>

#include "game_functions/time.g.h"
#include "game_functions/weather.g.h"
#include "wind.h"
#include "wind_core.h"

namespace kiln::wind {
namespace {

namespace gf = kiln::gate::functions;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
Layout g_layout;

// What the last weather update of the running server world left. ws null: none yet.
struct Snapshot {
    const void* ws = nullptr;
    int64_t now = 0;  // the weather clock of that update
    Drift drift;
};
std::mutex g_mu;  // g_snapshot only; never held across a call into the game
Snapshot g_snapshot;
std::atomic<const void*> g_server_ws{nullptr};
std::atomic<bool> g_read_broken{false}, g_sample_broken{false};
bool g_logged = false;  // tick thread: the first drift of a world

void logf(int32_t level, const char* fmt, ...) {
    char buf[512];
    va_list ap;
    va_start(ap, fmt);
    int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if (static_cast<size_t>(n) >= sizeof buf) n = sizeof buf - 1;
    g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n)});
}

Snapshot snapshot() {
    std::lock_guard lock(g_mu);
    return g_snapshot;
}

// The server world's own WeatherSystem (a game that hosts its world also has a client world with one).
const void* server_weather() {
    const uintptr_t world = g_api->world(KILN_WORLD_SERVER);
    if (!world) return nullptr;
    return reinterpret_cast<const void*>(g_api->singleton(world, KilnStr{"WeatherSystem", 13}));
}

bool guarded_read(const uint8_t* ws, const uint8_t* res, int64_t now, uint32_t* mode, Drift* out) {
    __try {
        *mode = get<uint32_t>(ws, g_layout.mode);
        if (*mode == 0) *out = read_drift(ws, res, g_layout, now);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void on_layers_after(gf::time::weatherUpdateLayers::AfterEvent& ev) {
    if (ev.cancelled() || ev.unwinding() || g_read_broken.load(std::memory_order_relaxed)) return;
    const auto* ws = static_cast<const uint8_t*>(ev.weatherSystem);
    const auto* res = static_cast<const uint8_t*>(ev.weatherRes);
    if (!ws || !res) return;
    if (g_server_ws.load(std::memory_order_relaxed) != ws) {
        if (server_weather() != ws) return;
        g_server_ws.store(ws);
    }
    uint32_t mode = 0;
    Drift drift;
    if (!guarded_read(ws, res, ev.now, &mode, &drift)) {
        g_read_broken.store(true);
        {
            std::lock_guard lock(g_mu);
            g_snapshot = {};
        }
        logf(KILN_LOG_ERROR, "wind: reading the server's weather faulted; kiln.wind is off until a restart");
        return;
    }
    if (mode != 0) return;
    {
        std::lock_guard lock(g_mu);
        g_snapshot = Snapshot{ws, ev.now, drift};
    }
    if (!g_logged && drift.has) {
        g_logged = true;
        logf(KILN_LOG_INFO, "wind: the clouds drift to heading %.0f at %.1f m/s (read at each weather update; the game has "
             "no wind, its picture shows one fixed breeze)", drift.heading, drift.speed);
    }
}

void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    if (ev->kind != KILN_WORLD_SERVER) return;
    if (ev->event != KILN_WORLD_STARTED && ev->event != KILN_WORLD_STOPPING) return;
    g_server_ws.store(nullptr);
    g_logged = false;
    std::lock_guard lock(g_mu);
    g_snapshot = {};
}

// ---- table ----
KilnResult KILN_CALL drift(KilnCloudDrift* out) {
    if (!out || out->size < sizeof(KilnCloudDrift)) return KILN_ERR_INVALID_ARGUMENT;
    const Snapshot s = snapshot();
    if (!s.ws) return KILN_ERR_UNAVAILABLE;
    if (!s.drift.has) return KILN_ERR_NOT_FOUND;
    fill_drift(s.drift, out);
    return KILN_OK;
}

// The game's sampler at a transform whose position is all it reads. CallResult is trivially destructible (SEH).
bool guarded_sample(const void* ws, const void* transform, int64_t now, float out[4], KilnResult* status) {
    __try {
        const auto r = gf::weather::sampleAt::call(g_owner, out, ws, transform, now);
        *status = r.status;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

KilnResult sample_at(double x, double y, double z, float out[4], Snapshot* at) {
    struct alignas(16) Transform {  // keen::WorldTransform begins with the position (32.32 fixed); the rest stays zero
        int64_t x, y, z;
        uint8_t rest[40];
    } t{};
    if (!to_fixed(x, &t.x) || !to_fixed(y, &t.y) || !to_fixed(z, &t.z)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    *at = snapshot();
    // only the WeatherSystem that the last update ran, while it is still the server world's
    if (!at->ws || g_sample_broken.load() || server_weather() != at->ws) return KILN_ERR_UNAVAILABLE;
    KilnResult status = KILN_ERR_INTERNAL;
    // the core catches a fault inside the game's function and answers KILN_GF_ERR_FAULTED
    if (!guarded_sample(at->ws, &t, at->now, out, &status) || status == KILN_GF_ERR_FAULTED) {
        g_sample_broken.store(true);
        logf(KILN_LOG_ERROR, "wind: the game's weather sampler faulted; the weather at a place is off until a restart");
        return KILN_ERR_INTERNAL;
    }
    if (status != KILN_OK) return status;
    return sample_ok(out) ? KILN_OK : KILN_ERR_INTERNAL;
}

KilnResult KILN_CALL weather_at(double x, double y, double z, KilnWeatherAt* out) {
    if (!out || out->size < sizeof(KilnWeatherAt)) return KILN_ERR_INVALID_ARGUMENT;
    float s[4] = {};
    Snapshot at;
    const KilnResult rc = sample_at(x, y, z, s, &at);
    if (rc != KILN_OK) return rc;
    out->clear = static_cast<float>(unit(s[0]));  // sample_ok lets a rounding error past 0 or 1 through
    out->rain = static_cast<float>(unit(s[1]));
    out->snow = static_cast<float>(unit(s[2]));
    out->blizzard = static_cast<float>(unit(s[3]));
    return KILN_OK;
}

KilnResult KILN_CALL wind_at(double x, double y, double z, KilnWindAt* out) {
    if (!out || out->size < sizeof(KilnWindAt)) return KILN_ERR_INVALID_ARGUMENT;
    float s[4] = {};
    Snapshot at;
    const KilnResult rc = sample_at(x, y, z, s, &at);
    if (rc != KILN_OK) return rc;
    fill_wind(at.drift, s, out);
    return KILN_OK;
}

const KilnWindApi kTable = {{sizeof(KilnWindApi), KILN_WIND_VERSION}, &drift, &weather_at, &wind_at};

bool constant(const char* name, int64_t* out) { return g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK; }

bool read_layout(Layout* l) {
    return constant("time/weather.mode", &l->mode) && constant("time/weather.layers", &l->layers) &&
           constant("time/weather.layer_count", &l->layer_count) && constant("time/weather.layer_stride", &l->layer_stride) &&
           constant("time/weather.layer_cur", &l->layer_cur) && constant("time/weather.layer_prev", &l->layer_prev) &&
           constant("time/weather.inst_shift", &l->inst_shift) && constant("time/weather.inst_mask", &l->inst_mask) &&
           constant("time/weather.inst_page_count", &l->inst_page_count) &&
           constant("time/weather.inst_pages", &l->inst_pages) && constant("time/weather.inst_stride", &l->inst_stride) &&
           constant("time/weather.inst_phenomenon", &l->phenomenon) && constant("time/weather.inst_rotation", &l->rotation) &&
           constant("time/weather.inst_speed", &l->speed) && constant("time/weather.inst_spawned", &l->spawned) &&
           constant("time/weather.inst_despawn", &l->despawn) && constant("time/weather.res_phenomena", &l->res_phenomena) &&
           constant("time/weather.res_phenomenon_stride", &l->phenomenon_stride) &&
           constant("time/weather.res_phen_spawn_fade", &l->spawn_fade) &&
           constant("time/weather.res_phen_despawn_fade", &l->despawn_fade);
}

}  // namespace

void start(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    const bool on = api->feature(KilnStr{"time.wind", 9}) && gf::time::weatherUpdateLayers::is_resolved() &&
                    gf::weather::sampleAt::is_resolved();
    if (!on || !read_layout(&g_layout)) {
        logf(KILN_LOG_WARN, "wind: feature time.wind unavailable on this build; kiln.wind is off");
        return;
    }
    if (!layout_ok(g_layout)) {
        logf(KILN_LOG_WARN, "wind: the weather's layout differs from the known one (instance %lld B, phenomenon %lld B); "
             "kiln.wind is off", static_cast<long long>(g_layout.inst_stride),
             static_cast<long long>(g_layout.phenomenon_stride));
        return;
    }
    // The server world's own WeatherSystem is found by name, and a game that hosts must hear when that world closes (a
    // dedicated server ends with it): without either the reads would answer nothing for ever, or read a closed world.
    if (!api->feature(KilnStr{"singletons", 10}) ||
        (api->side() == KILN_SIDE_CLIENT && !api->feature(KilnStr{"world.lifecycle", 15}))) {
        logf(KILN_LOG_WARN, "wind: this build lacks singletons or world.lifecycle, which finding the server's weather needs; "
             "kiln.wind is off");
        return;
    }
    KilnHandle h = 0;
    if (api->subscribe_world(owner, &on_world, nullptr, &h) != KILN_OK) {
        logf(KILN_LOG_WARN, "wind: cannot follow the server world's lifetime; kiln.wind is off");
        return;
    }
    auto sub = gf::time::weatherUpdateLayers::after(owner, &on_layers_after, 0, 0, "wind.weatherUpdateLayers");
    if (!sub) {
        logf(KILN_LOG_ERROR, "wind: hooking WeatherUpdateLayers failed (%d); kiln.wind is off", sub.status());
        return;
    }
    sub.detach();
    if (api->register_service(owner, KilnStr{KILN_WIND_SERVICE, sizeof(KILN_WIND_SERVICE) - 1}, &kTable) != KILN_OK)
        logf(KILN_LOG_WARN, "wind: kiln.wind was not published");
}

}  // namespace kiln::wind
