// SPDX-License-Identifier: MIT
// kiln.wind's own code (wind.cpp) on the host, over the real game-function dispatcher and a stand-in core: when it is
// published, which WeatherSystem it reads, what a world that starts, closes or loses its weather leaves behind, threads,
// and a fault in the game's sampler. C++ exceptions stand in for SEH (stubs/windows.h); the game's code does not run.
#include <cstdio>
#include <map>
#include <string>

#include "fake_gf.h"
#include "wind.cpp"
#include "wind_fake_test.h"

namespace {
using namespace kiln::wind::test;
namespace gfn = kiln::gate::functions;
int failures = 0;
void check(bool ok, const char* what) { std::printf("%s %s\n", ok ? "PASS" : "FAIL", what); failures += !ok; }

constexpr uintptr_t kWorldA = 0x1000, kWorldB = 0x2000;
kiln_rules_test::GfHost gate;
std::map<std::string, bool> features;
std::map<std::string, int64_t> constants;
std::map<uintptr_t, const void*> weather_of;  // world -> its "WeatherSystem" singleton
uintptr_t server_world;
uint32_t side;
bool tick_thread;
const KilnWindApi* wind;
KilnWorldEventFn world_event;
std::string logged;
std::string text(KilnStr s) { return {s.ptr, s.len}; }

struct Sampled {  // what the game's sampler was asked, and what it answers
    int calls = 0;
    const void* ws = nullptr;
    int64_t x = 0, y = 0, z = 0, now = 0;
    float out[4] = {0.25f, 0.75f, 0, 0};
    bool fault = false;
} sampled;

bool sampler(uintptr_t, KilnCallFrame* f, uint32_t) {
    ++sampled.calls;
    if (sampled.fault) return false;  // the core's guard: the game's function faulted
    sampled.ws = gfn::detail::read_arg<const void*, 1>(f);
    const auto* at = gfn::detail::read_arg<const int64_t*, 2>(f);
    sampled.x = at[0];
    sampled.y = at[1];
    sampled.z = at[2];
    sampled.now = gfn::detail::read_arg<int64_t, 3>(f);
    std::memcpy(gfn::detail::read_arg<void*, 0>(f), sampled.out, sizeof sampled.out);
    return true;
}

KilnApi core_api() {
    KilnApi a{};
    a.size = sizeof a;
    a.abi_version = KILN_ABI_VERSION;
    a.log = [](KilnOwner, int32_t, KilnStr s) { logged += text(s) + "\n"; };
    a.feature = [](KilnStr s) { return features[text(s)]; };
    a.constant = [](KilnStr s, int64_t* out) -> KilnResult {
        const auto it = constants.find(text(s));
        if (it == constants.end()) return KILN_ERR_NOT_FOUND;
        *out = it->second;
        return KILN_OK;
    };
    a.on_tick_thread = [] { return tick_thread; };
    a.side = [] { return side; };
    a.world = [](uint32_t kind) { return kind == KILN_WORLD_SERVER ? server_world : uintptr_t{0}; };
    a.singleton = [](uintptr_t w, KilnStr s) {
        return text(s) == "WeatherSystem" ? reinterpret_cast<uintptr_t>(weather_of[w]) : uintptr_t{0};
    };
    a.subscribe_world = [](KilnOwner, KilnWorldEventFn fn, void*, KilnHandle* h) -> KilnResult {
        world_event = fn;
        *h = 1;
        return KILN_OK;
    };
    a.register_service = [](KilnOwner, KilnStr s, const void* t) -> KilnResult {
        if (text(s) == KILN_WIND_SERVICE) wind = static_cast<const KilnWindApi*>(t);
        return KILN_OK;
    };
    return a;
}
KilnApi api;

// A process that starts anew, with everything there; `change` takes something away before kiln.wind starts.
template <typename Change>
bool boot(Change change) {
    const Fake f;
    features = {{"time.wind", true}, {"singletons", true}, {"world.lifecycle", true}};
    constants = {{"mode", f.l.mode}, {"layers", f.l.layers}, {"layer_count", f.l.layer_count},
                 {"layer_stride", f.l.layer_stride}, {"layer_cur", f.l.layer_cur}, {"layer_prev", f.l.layer_prev},
                 {"inst_shift", f.l.inst_shift}, {"inst_mask", f.l.inst_mask}, {"inst_page_count", f.l.inst_page_count},
                 {"inst_pages", f.l.inst_pages}, {"inst_stride", f.l.inst_stride}, {"inst_phenomenon", f.l.phenomenon},
                 {"inst_rotation", f.l.rotation}, {"inst_speed", f.l.speed}, {"inst_spawned", f.l.spawned},
                 {"inst_despawn", f.l.despawn}, {"res_phenomena", f.l.res_phenomena},
                 {"res_phenomenon_stride", f.l.phenomenon_stride}, {"res_phen_spawn_fade", f.l.spawn_fade},
                 {"res_phen_despawn_fade", f.l.despawn_fade}};
    std::map<std::string, int64_t> named;
    for (const auto& [k, v] : constants) named["time/weather." + k] = v;
    constants = named;
    weather_of.clear();
    server_world = 0;
    side = KILN_SIDE_SERVER;
    tick_thread = true;
    wind = nullptr;
    world_event = nullptr;
    logged.clear();
    sampled = {};
    kiln::wind::g_snapshot = {};
    kiln::wind::g_server_ws.store(nullptr);
    kiln::wind::g_read_broken.store(false);
    kiln::wind::g_sample_broken.store(false);
    kiln::wind::g_layout = {};
    change();
    gate.side = side;
    gate.symbols = {{"time/WeatherUpdateLayers", 0x10}, {"weather/SampleAt", 0x20}};
    gate.custom_call_with_frame = sampler;
    gate.rebuild();
    api = core_api();
    kiln::wind::start(&api, 1);
    return wind != nullptr;
}
bool boot() { return boot([] {}); }

void event(uint32_t what, uint32_t kind, uintptr_t world) {
    KilnWorldEvent e{sizeof(KilnWorldEvent), what, kind, 1, world};
    world_event(&e, nullptr);
}
void update(Fake& f, int64_t now) { gfn::time::weatherUpdateLayers::invoke_for_test(f.ws.data(), f.res.data(), now, nullptr); }
KilnResult drift(KilnCloudDrift* d) {
    *d = {};
    d->size = sizeof *d;
    return wind->drift(d);
}
KilnResult drift() {
    KilnCloudDrift d;
    return drift(&d);
}
KilnResult weather_at(double x = 0, double y = 0, double z = 0) {
    KilnWeatherAt w{sizeof(KilnWeatherAt), 0, 0, 0, 0};
    return wind->weather_at(x, y, z, &w);
}

void publish_tests() {
    check(boot(), "with everything there kiln.wind is published");
    check(!boot([] { features["time.wind"] = false; }), "a build without time.wind has no kiln.wind");
    check(!boot([] { features["singletons"] = false; }) && logged.find("singletons") != std::string::npos,
          "without the core's lookup of a world's objects kiln.wind is off and says so: it could only answer nothing");
    check(!boot([] { constants.erase("time/weather.inst_speed"); }), "a missing constant turns it off");
    check(!boot([] { constants["time/weather.inst_stride"] = 16; }), "a layout that can't be turns it off");
    check(!boot([] {
        side = KILN_SIDE_CLIENT;
        features["world.lifecycle"] = false;
    }), "a game that can host needs to hear when its world closes");
    check(boot([] { features["world.lifecycle"] = false; }), "a dedicated server ends with its world and does not");
}

void world_tests() {
    Fake a, b;
    a.running(a.add(0, 1, 0, 0, 0.0f, 20.0f, 0, kiln::wind::kForever), 0);        // east, 20 m/s
    b.running(b.add(0, 1, 0, 0, kPi / 2, 30.0f, 0, kiln::wind::kForever), 0);  // north, 30 m/s
    boot();
    check(drift() == KILN_ERR_UNAVAILABLE && weather_at() == KILN_ERR_UNAVAILABLE && sampled.calls == 0,
          "before a world's first weather update nothing is known, and the game is not called");

    server_world = kWorldA;
    weather_of[kWorldA] = a.ws.data();
    event(KILN_WORLD_STARTED, KILN_WORLD_SERVER, kWorldA);
    update(b, kSecond);  // another world's weather (the client world of a game that hosts)
    check(drift() == KILN_ERR_UNAVAILABLE, "another world's weather is not the server's");
    update(a, kSecond);
    KilnCloudDrift d;
    check(drift(&d) == KILN_OK && std::fabs(d.heading_deg - 90) < 0.01 && d.speed_mps == 20 && std::fabs(d.dir_x - 1) < 1e-3,
          "the server world's clouds are the drift");
    KilnCloudDrift small{};
    check(wind->drift(&small) == KILN_ERR_INVALID_ARGUMENT, "a caller that does not say its size is told");

    check(weather_at(100.5, 20, -3) == KILN_OK && sampled.ws == a.ws.data() && sampled.now == kSecond &&
              sampled.x == (int64_t{201} << 31) && sampled.y == (int64_t{20} << 32) && sampled.z == -(int64_t{3} << 32),
          "the game's sampler is asked about the place, on the weather's clock");
    KilnWindAt w{};
    w.size = sizeof w;
    check(wind->wind_at(0, 0, 0, &w) == KILN_OK && std::fabs(w.strength - (0.10 + 0.40 * 0.4 + 0.30 * 0.75)) < 1e-3 &&
              w.force == KILN_WIND_BREEZY && w.has_direction && std::fabs(w.dir_x - 1) < 1e-3,
          "the wind is the rule over both");
    const int before = sampled.calls;
    check(weather_at(NAN) == KILN_ERR_INVALID_ARGUMENT && weather_at(0, 2e6) == KILN_ERR_INVALID_ARGUMENT && sampled.calls == before,
          "no place, no call of the game");

    tick_thread = false;
    check(weather_at() == KILN_ERR_WRONG_THREAD && sampled.calls == before && drift() == KILN_OK,
          "off the tick thread the game is not called and the drift still reads");
    tick_thread = true;

    weather_of[kWorldA] = nullptr;  // the world lost its WeatherSystem
    check(weather_at() == KILN_ERR_UNAVAILABLE && sampled.calls == before, "a WeatherSystem that is gone is not passed to the game");
    weather_of[kWorldA] = a.ws.data();

    // the world closes: STOPPING while it is still intact, then the core forgets it
    event(KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 0);
    check(drift() == KILN_OK, "another world's end changes nothing");
    event(KILN_WORLD_STOPPING, KILN_WORLD_SERVER, kWorldA);
    server_world = 0;
    update(a, 2 * kSecond);
    check(drift() == KILN_ERR_UNAVAILABLE && weather_at() == KILN_ERR_UNAVAILABLE && sampled.calls == before,
          "after a world closed nothing of it is told or read, not even by a late update");

    server_world = kWorldB;
    weather_of[kWorldB] = b.ws.data();
    event(KILN_WORLD_STARTED, KILN_WORLD_SERVER, kWorldB);
    update(b, kSecond);
    check(drift(&d) == KILN_OK && d.speed_mps == 30 && std::fabs(d.dir_z - 1) < 1e-3 && weather_at() == KILN_OK &&
              sampled.ws == b.ws.data(),
          "the next world's weather is its own");

    b.running(0, 0);
    update(b, 2 * kSecond);
    w = {};
    w.size = sizeof w;
    check(drift() == KILN_ERR_NOT_FOUND && wind->wind_at(0, 0, 0, &w) == KILN_OK && !w.has_direction && w.dir_x == 0 && w.dir_z == 0,
          "a world whose clouds were taken away has no drift, and its wind no direction");
    uint32_t joined = 1;
    std::memcpy(b.ws.data() + b.l.mode, &joined, sizeof joined);
    boot();
    server_world = kWorldB;
    weather_of[kWorldB] = b.ws.data();
    update(b, kSecond);
    check(drift() == KILN_ERR_UNAVAILABLE, "a weather that only follows a server's is not read");
}

void fault_tests() {
    Fake a;
    a.running(a.add(0, 1, 0, 0, 0.0f, 20.0f, 0, kiln::wind::kForever), 0);
    const auto run = [&] {
        boot();
        server_world = kWorldA;
        weather_of[kWorldA] = a.ws.data();
        update(a, kSecond);
    };
    run();
    sampled.fault = true;
    check(weather_at() == KILN_ERR_INTERNAL && logged.find("sampler faulted") != std::string::npos,
          "a fault in the game's sampler is told, in kiln.log too");
    check(weather_at() == KILN_ERR_UNAVAILABLE && sampled.calls == 1 && drift() == KILN_OK,
          "and the sampler is not called again; the drift stays");
    run();
    sampled.out[1] = 7;
    check(weather_at() == KILN_ERR_INTERNAL, "numbers that are no weights are not passed on");
    run();
    sampled.out[0] = -0.0001f;
    sampled.out[1] = 1.0001f;
    KilnWeatherAt w{sizeof(KilnWeatherAt), 9, 9, 9, 9};
    check(wind->weather_at(0, 0, 0, &w) == KILN_OK && w.clear == 0 && w.rain == 1, "a rounding error stays inside 0 and 1");
}
}  // namespace

int main() {
    publish_tests();
    world_tests();
    fault_tests();
    std::printf("%s: %d failed\n", failures ? "FAILED" : "OK", failures);
    return failures ? 1 : 0;
}
