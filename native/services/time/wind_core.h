// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.wind's reads of the server's WeatherSystem, on byte pointers so the host test drives them
// with a fake one; wind.cpp calls them under SEH. No writes.)
//
// What needs no game call for kiln.wind (native/core/abi/services/kiln_wind.h; docs/re/wind.md): finding a weather
// instance by its handle, the game's own fade weights, the cloud layer's drift, and Kiln's own wind rule.
#pragma once
#include <cmath>
#include <cstdint>
#include <cstring>

#include "services/kiln_wind.h"

namespace kiln::wind {

// Where the fields are. The first group is kiln.time's (sigdb time/weather.mode ... layer_prev, res_phenomena,
// res_phenomenon_stride), the rest is read out of the game's own weather sampler (sigdb @time.weather_instances): the
// handle table of the WeatherSystem, the size of one entry (72 bytes in the server exe, 80 in the client exe's copy) and
// the fields of an instance.
struct Layout {
    int64_t mode = -1, layers = -1, layer_count = -1, layer_stride = -1, layer_cur = -1, layer_prev = -1;
    int64_t inst_shift = -1, inst_mask = -1, inst_page_count = -1, inst_pages = -1, inst_stride = -1;
    int64_t phenomenon = -1, rotation = -1, speed = -1, spawned = -1, despawn = -1;
    int64_t res_phenomena = -1, phenomenon_stride = -1, spawn_fade = -1, despawn_fade = -1;  // the record's fade times
};

// The parts the sampler's patterns fix byte for byte (they are the pattern): a page record is 64 bytes, its entries are
// at +8 and their count at +0x10; an entry's generation is its low 31 bits, the instance follows at +8.
constexpr int64_t kPageStride = 64;  // kiln-game-value: sigdb @time.weather_instances (its pattern holds the shift by 6: a build where it differs has no time.wind)
constexpr int64_t kPageEntries = 8;
constexpr int64_t kPageCount = 0x10;  // kiln-game-value: sigdb @time.weather_instances (its pattern holds this read)
constexpr int64_t kEntryInstance = 8;
constexpr int64_t kForever = INT64_MAX;

inline bool layout_ok(const Layout& l) {
    const int64_t all[] = {l.mode, l.layers, l.layer_count, l.layer_stride, l.layer_cur, l.layer_prev, l.inst_shift,
                           l.inst_mask, l.inst_page_count, l.inst_pages, l.inst_stride, l.phenomenon, l.rotation, l.speed,
                           l.spawned, l.despawn, l.res_phenomena, l.phenomenon_stride, l.spawn_fade, l.despawn_fade};
    for (const int64_t v : all)
        if (v < 0 || v > 0x1000) return false;
    return l.spawn_fade + 8 <= l.phenomenon_stride && l.despawn_fade + 8 <= l.phenomenon_stride && l.inst_stride >= 48 &&
           l.inst_stride <= 512 && l.despawn + 8 <= l.inst_stride - kEntryInstance;
}

template <typename T>
inline T get(const uint8_t* p, int64_t off) {
    T v;
    std::memcpy(&v, p + off, sizeof v);
    return v;
}

// The instance a handle names, as the game's sampler finds it: the low 16 bits are the slot (shifted to a page, masked to
// an entry), the high 16 the generation the entry must still carry. nullptr: no handle, a slot outside the table, or a
// stale handle.
inline const uint8_t* find_instance(const uint8_t* ws, uint32_t handle, const Layout& l) {
    if (!handle) return nullptr;
    const uint32_t slot = handle & 0xffffu;
    const uint8_t shift = ws[l.inst_shift];  // the game shifts by cl, x86 masks it to 6 bits
    const uint64_t page = static_cast<uint64_t>(slot) >> (shift & 63);
    const uint64_t index = slot & get<uint64_t>(ws, l.inst_mask);
    if (page >= get<uint64_t>(ws, l.inst_page_count)) return nullptr;
    const uint8_t* pages = get<const uint8_t*>(ws, l.inst_pages);
    if (!pages) return nullptr;
    const uint8_t* record = pages + page * kPageStride;
    if (index >= get<uint64_t>(record, kPageCount)) return nullptr;
    const uint8_t* entries = get<const uint8_t*>(record, kPageEntries);
    if (!entries) return nullptr;
    const uint8_t* entry = entries + index * l.inst_stride;
    if ((get<uint32_t>(entry, 0) & 0x7fffffffu) != handle >> 16) return nullptr;
    return entry + kEntryInstance;
}

// One running cloud instance.
struct Cloud {
    float rotation = 0, speed = 0;            // the way it goes (radians) and how fast (m/s of the weather's clock)
    int64_t spawned = 0, despawn = kForever;  // on the weather clock
    int64_t fade_in = 0, fade_out = 0;        // its phenomenon's
};

// to - from on the weather clock, saturated as the game does it (INT64_MAX is "never").
inline int64_t clock_between(int64_t from, int64_t to) {
    if (to == kForever) return from == kForever ? 0 : kForever;
    if (to == INT64_MIN) return from == INT64_MIN ? 0 : INT64_MIN;
    if (from == kForever) return INT64_MIN;
    if (from == INT64_MIN) return kForever;
    return to - from;
}

// The game's fade of an instance: how far `to - from` has got through `duration`, 0..1; 1 when there is no fade.
inline double fade(int64_t from, int64_t to, int64_t duration) {
    if (duration <= 0) return 1.0;
    const int64_t d = clock_between(from, to);
    if (d <= 0) return 0.0;
    return d >= duration ? 1.0 : static_cast<double>(d) / static_cast<double>(duration);
}

// The instance's share of the weather now. One whose despawn time passed counts for nothing, with or without a fade.
inline double weight(const Cloud& c, int64_t now) {
    if (c.despawn != kForever && now >= c.despawn) return 0.0;
    return fade(c.spawned, now, c.fade_in) * fade(now, c.despawn, c.fade_out);
}

struct Drift {
    bool has = false;
    float heading = 0, speed = 0;  // degrees 0..360 (0 north +z, 90 east +x); m/s
};

constexpr double kDegrees = 57.29577951308232;

// An instance moves its place by (cos r, 0, sin r) * speed * age: x is east, z north, so the compass heading is
// atan2(east, north) = atan2(cos r, sin r).
inline double heading_of(float rotation) {
    double h = std::atan2(std::cos(static_cast<double>(rotation)), std::sin(static_cast<double>(rotation))) * kDegrees;
    return h < 0 ? h + 360.0 : h;
}

// The layer's drift from the instance fading out (`before`, may be null) and the current one (`now_running`, may be
// null): each by the game's own fade weight, so a change of cloud weather turns and speeds up over the game's fade
// instead of jumping. The heading takes the shorter way round.
inline Drift blend(const Cloud* before, const Cloud* current, int64_t now) {
    Drift d;
    if (!before && !current) return d;
    const Cloud* a = before ? before : current;
    const Cloud* b = current ? current : before;
    double t = 1.0;  // the share of b
    if (a != b) {
        const double wa = weight(*a, now), wb = weight(*b, now);
        if (wa + wb > 1e-6) t = wb / (wa + wb);
    }
    const double ha = heading_of(a->rotation), hb = heading_of(b->rotation);
    double turn = std::fmod(hb - ha, 360.0);
    if (turn > 180.0) turn -= 360.0;
    if (turn < -180.0) turn += 360.0;
    double h = std::fmod(ha + t * turn, 360.0);
    if (h < 0) h += 360.0;
    d.has = true;
    d.heading = static_cast<float>(h >= 359.99999 ? 0.0 : h);
    d.speed = static_cast<float>(a->speed + t * (b->speed - a->speed));
    return d;
}

// The instance behind a layer's handle as a Cloud. false: none, not of the cloud layer (0), or numbers that are no drift.
// `resource` (may be null) is the WeatherSystemResource, for the fade times.
inline bool read_cloud(const uint8_t* ws, const uint8_t* resource, uint32_t handle, const Layout& l, Cloud* out) {
    const uint8_t* inst = find_instance(ws, handle, l);
    if (!inst || inst[0] != 0) return false;
    Cloud c;
    c.rotation = get<float>(inst, l.rotation);
    c.speed = get<float>(inst, l.speed);
    c.spawned = get<int64_t>(inst, l.spawned);
    c.despawn = get<int64_t>(inst, l.despawn);
    if (!std::isfinite(c.rotation) || !std::isfinite(c.speed) || c.speed < 0 || c.speed > 1000) return false;
    if (resource) {
        // a BlobArray: {i32 offset from the field, u32 count}
        const uint8_t* field = resource + l.res_phenomena;
        const int32_t rel = get<int32_t>(field, 0);
        const uint32_t count = get<uint32_t>(field, 4);  // kiln-game-value: not a game value: the engine's BlobArray {i32 offset, u32 count}
        const uint32_t index = inst[l.phenomenon];
        if (rel && index < count) {
            const uint8_t* record = field + rel + static_cast<int64_t>(index) * l.phenomenon_stride;
            c.fade_in = get<int64_t>(record, l.spawn_fade);
            c.fade_out = get<int64_t>(record, l.despawn_fade);
        }
    }
    *out = c;
    return true;
}

// The cloud layer's drift now. Layer 0 is the clouds over the whole world.
inline Drift read_drift(const uint8_t* ws, const uint8_t* resource, const Layout& l, int64_t now) {
    const uint8_t* layers = get<const uint8_t*>(ws, l.layers);
    if (!layers || get<uint64_t>(ws, l.layer_count) == 0) return {};
    Cloud before, current;
    const bool has_before = read_cloud(ws, resource, get<uint32_t>(layers, l.layer_prev), l, &before);
    const bool has_current = read_cloud(ws, resource, get<uint32_t>(layers, l.layer_cur), l, &current);
    return blend(has_before ? &before : nullptr, has_current ? &current : nullptr, now);
}

// ---- Kiln's own wind (the rule is written out in kiln_wind.h and docs/kiln/services/time.md) ----
inline double unit(double v) { return v > 0 ? (v < 1 ? v : 1) : 0; }  // NaN: 0

inline float strength(const Drift& d, float rain, float snow, float blizzard) {
    const double fast = d.has ? unit((static_cast<double>(d.speed) - 10.0) / 25.0) : 0.0;
    const double wet = unit(static_cast<double>(rain) + static_cast<double>(snow));
    return static_cast<float>(unit(0.10 + 0.40 * fast + 0.30 * wet + 0.65 * unit(blizzard)));
}

// The thresholds are compared with a hair of slack, so a sum that is a threshold by the rule is not one float step short.
inline uint32_t force_of(float s) {
    constexpr float kSlack = 1e-5f;
    if (s >= 0.75f - kSlack) return KILN_WIND_STORM;
    if (s >= 0.55f - kSlack) return KILN_WIND_STRONG;
    if (s >= 0.25f - kSlack) return KILN_WIND_BREEZY;
    return KILN_WIND_CALM;
}

inline void direction_of(float heading, float* x, float* z) {
    const double r = static_cast<double>(heading) / kDegrees;
    *x = static_cast<float>(std::sin(r));
    *z = static_cast<float>(std::cos(r));
}

inline void fill_drift(const Drift& d, KilnCloudDrift* out) {
    out->reserved = 0;
    out->heading_deg = d.heading;
    out->speed_mps = d.speed;
    direction_of(d.heading, &out->dir_x, &out->dir_z);
}

inline void fill_wind(const Drift& d, const float sample[4], KilnWindAt* out) {
    out->strength = strength(d, sample[1], sample[2], sample[3]);
    out->force = force_of(out->strength);
    out->has_direction = d.has ? 1 : 0;
    out->heading_deg = d.has ? d.heading : 0;
    out->dir_x = out->dir_z = 0;
    if (d.has) direction_of(d.heading, &out->dir_x, &out->dir_z);
}

// A position in metres as the game's 32.32 fixed point. false: not finite, or farther from the origin than any world.
inline bool to_fixed(double metres, int64_t* out) {
    if (!std::isfinite(metres) || std::fabs(metres) > 1'000'000.0) return false;
    *out = static_cast<int64_t>(std::llround(metres * 4294967296.0));
    return true;
}

// The four weights as the game's sampler wrote them. false: not weights (a fault of the call, never passed on).
inline bool sample_ok(const float s[4]) {
    for (int i = 0; i < 4; ++i)
        if (!std::isfinite(s[i]) || s[i] < -0.001f || s[i] > 1.001f) return false;
    return true;
}

}  // namespace kiln::wind
