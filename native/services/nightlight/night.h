// SPDX-License-Identifier: MIT
// gate: binder definitions (kiln.nightlight's edits of the light, exposure and fog blocks of the picture being drawn; every offset is a
// sigdb constant of render.night_light / render.night_fog_glow, every access goes through the caller's guarded Mem)
// What kiln.nightlight does at each of its five places in the game, without the game and without Windows: the service (nightlight.cpp)
// gives it guarded reads and writes, the host tests (tests/run.sh) give it plain buffers. docs/re/night-light.md has the functions.
#ifndef KILN_NIGHTLIGHT_NIGHT_H
#define KILN_NIGHTLIGHT_NIGHT_H
#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstdint>

namespace knl {

// [guess] The exposure of the game's own normal night. Nobody has read it in a running game yet (ClientNightLight.Eye gives it).
constexpr float kDefaultEyeLimit = 2.5f;

// The night being drawn. All 1 with eye_share 0: the game's own.
struct Values {
    float moon = 1, sky = 1, ambient = 1, fog_glow = 1;
    float eye_limit = kDefaultEyeLimit;  // the highest exposure at night
    float eye_share = 0;                 // how much of that limit applies, 0..1
};

inline bool changes_nothing(const Values& v) {
    return v.moon == 1 && v.sky == 1 && v.ambient == 1 && v.fog_glow == 1 && v.eye_share == 0;
}

// How much the eye has to be held back for a darkening: nothing at the game's own night, fully from half strength down, so a hold
// near 1 starts without a jump.
inline float share_for(const Values& v) {
    const float s = std::min(std::min(v.moon, v.sky), v.ambient);
    return std::clamp((1.0f - s) / 0.5f, 0.0f, 1.0f);
}

// What a caller asked for as a target; false: refused (NaN, infinite, or a negative strength). eye_limit 0 or less: the default.
inline bool target(float moon, float sky, float ambient, float fog_glow, float eye_limit, Values* out) {
    for (const float s : {moon, sky, ambient, fog_glow})
        if (!std::isfinite(s) || s < 0) return false;
    if (!std::isfinite(eye_limit)) return false;
    Values v;
    v.moon = moon;
    v.sky = sky;
    v.ambient = ambient;
    v.fog_glow = fog_glow;
    v.eye_limit = eye_limit > 0 ? eye_limit : kDefaultEyeLimit;
    v.eye_share = eye_limit > 0 ? 1.0f : share_for(v);  // a limit a caller names applies in full
    *out = v;
    return true;
}

inline bool same(const Values& a, const Values& b) {
    return a.moon == b.moon && a.sky == b.sky && a.ambient == b.ambient && a.fog_glow == b.fog_glow && a.eye_limit == b.eye_limit &&
           a.eye_share == b.eye_share;
}

// The way from the values being drawn to the last target, linear in time.
struct Ease {
    Values from, to;
    double start = 0, length = 0;  // seconds

    Values at(double now) const {
        const double t = length > 0 ? std::clamp((now - start) / length, 0.0, 1.0) : 1.0;
        if (t >= 1.0) return to;  // exactly: a released night is byte for byte the game's
        const float k = static_cast<float>(t);
        const auto mix = [k](float a, float b) { return a == b ? a : a + (b - a) * k; };
        Values v;
        v.moon = mix(from.moon, to.moon);
        v.sky = mix(from.sky, to.sky);
        v.ambient = mix(from.ambient, to.ambient);
        v.fog_glow = mix(from.fog_glow, to.fog_glow);
        v.eye_limit = mix(from.eye_limit, to.eye_limit);
        v.eye_share = mix(from.eye_share, to.eye_share);
        return v;
    }
    void set(const Values& next, double now, double seconds) {
        const double wanted = seconds > 0 ? seconds : 0;
        // the same night again (a retry for the hooks): the way there goes on, unless this one is quicker
        if (same(next, to) && wanted >= std::max(0.0, start + length - now)) return;
        from = at(now);
        to = next;
        start = now;
        length = wanted;
    }
};

// ---- the places in the game ----

struct Offsets {
    // the block of the sun and moon light function
    uint32_t light_active = 0, light_clouds = 0, light_moon = 0, light_sun_fade = 0, light_moon_fade = 0;
    uint32_t factors_sky = 0;  // the light factors' sky colour
    // the automatic exposure's object
    uint32_t eye_bins = 0, eye_average = 0, eye_main = 0, eye_second = 0, eye_inverse = 0, eye_automatic = 0;
    uint32_t fog_glow = 0;  // the fog object's own light
};

enum class Result {
    Ok,       // done (nothing to do included)
    Fault,    // a read or a write failed
    Strange,  // a value there can't be what the offset says: nothing was written
};

// One picture's state, handed from the light place to the later ones on the same thread.
struct Frame {
    float night = 0;  // the game's moon fade: 0 day .. 1 night
    Values v;
    bool sky_pending = false, eye_pending = false;
};

struct EyeSeen {
    bool known = false;
    float average = 0, exposure = 0, used = 0;
};

inline bool colour(const float c[3]) {
    for (int i = 0; i < 3; ++i)
        if (!std::isfinite(c[i]) || c[i] < 0 || c[i] > 1e7f) return false;
    return true;
}
inline bool fade(float f) { return std::isfinite(f) && f >= 0 && f <= 1; }
inline bool exposure_value(float e) { return std::isfinite(e) && e > 0 && e < 1e6f; }

// `c` times a factor that goes from 1 by day to `strength` at night. False: nothing changes.
inline bool scale(float c[3], float night, float strength) {
    if (!(night > 0) || strength == 1) return false;
    const float f = night >= 1 ? strength : 1.0f + (strength - 1.0f) * night;
    for (int i = 0; i < 3; ++i) c[i] *= f;
    return true;
}

// After the sun and moon light of one world picture is computed. `block`: the function's output.
// Mem: bool read(uintptr_t, void*, size_t), bool write(uintptr_t, const void*, size_t), both false instead of faulting.
template <class Mem>
Result on_light(Mem& m, uintptr_t block, const Offsets& o, const Values& v, Frame* frame, float* night_seen) {
    *frame = Frame{};
    float sun = 0, night = 0;
    if (!m.read(block + o.light_sun_fade, &sun, sizeof sun) || !m.read(block + o.light_moon_fade, &night, sizeof night))
        return Result::Fault;
    if (!fade(sun) || !fade(night)) return Result::Strange;
    *night_seen = night;
    frame->night = night;
    frame->v = v;
    frame->sky_pending = frame->eye_pending = true;
    if (!(night > 0) || changes_nothing(v)) return Result::Ok;

    float active[3], clouds[3], moon[3];
    if (!m.read(block + o.light_active, active, sizeof active) || !m.read(block + o.light_clouds, clouds, sizeof clouds) ||
        !m.read(block + o.light_moon, moon, sizeof moon))
        return Result::Fault;
    if (!colour(active) || !colour(clouds) || !colour(moon)) return Result::Strange;
    // the active light is the moon's (its fade included) once the sun's fade is gone
    if (sun == 0 && v.moon != 1) {
        for (float& c : active) c *= v.moon;
        if (!m.write(block + o.light_active, active, sizeof active)) return Result::Fault;
    }
    // the clouds keep the sun until the moon's fade is complete, and are the moon's from there
    if (night >= 1 && v.moon != 1) {
        for (float& c : clouds) c *= v.moon;
        if (!m.write(block + o.light_clouds, clouds, sizeof clouds)) return Result::Fault;
    }
    if (scale(moon, night, v.sky) && !m.write(block + o.light_moon, moon, sizeof moon)) return Result::Fault;
    return Result::Ok;
}

// After the light factors of the same picture are filled. `factors`: that block.
template <class Mem>
Result on_sky(Mem& m, uintptr_t factors, const Offsets& o, Frame* frame) {
    if (!frame->sky_pending) return Result::Ok;  // no world light before it: an icon or a menu scene
    frame->sky_pending = false;
    if (!(frame->night > 0) || frame->v.ambient == 1) return Result::Ok;
    float c[3];
    if (!m.read(factors + o.factors_sky, c, sizeof c)) return Result::Fault;
    if (!colour(c)) return Result::Strange;
    if (scale(c, frame->night, frame->v.ambient) && !m.write(factors + o.factors_sky, c, sizeof c)) return Result::Fault;
    return Result::Ok;
}

// Before the eye averages a new histogram: its black bin counts as bright when more of the picture is black than the eye leaves out,
// so black moves into the darkest real bin while the night is darkened.
template <class Mem>
Result on_eye_histogram(Mem& m, uintptr_t eye, const Offsets& o, const Frame& frame) {
    if (!frame.eye_pending) return Result::Ok;
    const float amount = share_for(frame.v) * frame.night;
    if (!(amount > 0)) return Result::Ok;
    uint32_t bins[2];
    if (!m.read(eye + o.eye_bins, bins, sizeof bins)) return Result::Fault;
    const uint32_t moved = amount >= 1 ? bins[0] : static_cast<uint32_t>(static_cast<double>(bins[0]) * amount);
    if (!moved) return Result::Ok;
    if (bins[1] > UINT32_MAX - moved) return Result::Strange;  // a picture has nowhere near 4 billion pixels
    bins[0] -= moved;
    bins[1] += moved;
    return m.write(eye + o.eye_bins, bins, sizeof bins) ? Result::Ok : Result::Fault;
}

// The exposure to draw with, `amount` of the way (in stops) from the game's to the limit. Never above the game's.
inline float limited(float exposure, float limit, float amount) {
    if (!(amount > 0) || !(limit > 0) || !(exposure > limit)) return exposure;
    if (amount >= 1) return limit;
    return exposure * std::pow(limit / exposure, amount);
}

// After the eye has set the picture's exposure.
template <class Mem>
Result on_eye_done(Mem& m, uintptr_t eye, const Offsets& o, Frame* frame, EyeSeen* seen) {
    if (!frame->eye_pending) return Result::Ok;
    frame->eye_pending = false;
    float average = 0, main = 0, second = 0;
    uint8_t automatic = 0;
    if (!m.read(eye + o.eye_average, &average, sizeof average) || !m.read(eye + o.eye_main, &main, sizeof main) ||
        !m.read(eye + o.eye_second, &second, sizeof second) || !m.read(eye + o.eye_automatic, &automatic, sizeof automatic))
        return Result::Fault;
    if (!std::isfinite(average) || std::fabs(average) > 100 || !exposure_value(main) || !exposure_value(second) || automatic > 1)
        return Result::Strange;
    seen->known = true;
    seen->average = average;
    seen->exposure = seen->used = main;
    if (!automatic) return Result::Ok;  // the game asked for a fixed exposure: not the eye's to limit
    const float amount = frame->v.eye_share * frame->night;
    const float next = limited(main, frame->v.eye_limit, amount), next_second = limited(second, frame->v.eye_limit, amount);
    if (next != main) {
        const float inverse = 1.0f / next;
        if (!m.write(eye + o.eye_main, &next, sizeof next) || !m.write(eye + o.eye_inverse, &inverse, sizeof inverse))
            return Result::Fault;
        seen->used = next;
    }
    if (next_second != second && !m.write(eye + o.eye_second, &next_second, sizeof next_second)) return Result::Fault;
    return Result::Ok;
}

// After the fog update has stored the fog's own light. `night`: the last world picture's.
template <class Mem>
Result on_fog_glow(Mem& m, uintptr_t fog, const Offsets& o, float night, float strength) {
    if (!(night > 0) || strength == 1) return Result::Ok;
    float c[3];
    if (!m.read(fog + o.fog_glow, c, sizeof c)) return Result::Fault;
    if (!colour(c)) return Result::Strange;
    if (scale(c, night, strength) && !m.write(fog + o.fog_glow, c, sizeof c)) return Result::Fault;
    return Result::Ok;
}

// Offsets a build's instructions could give: inside the blocks' size and float aligned (the eye's flag is a byte).
inline bool light_offsets_ok(const Offsets& o) {
    const auto in = [](uint32_t at, uint32_t size, uint32_t block) { return at % 4 == 0 && at <= block - size; };
    return in(o.light_active, 12, 0x90) && in(o.light_clouds, 12, 0x90) && in(o.light_moon, 12, 0x90) &&
           in(o.light_sun_fade, 4, 0x90) && in(o.light_moon_fade, 4, 0x90) && in(o.factors_sky, 12, 0x44) &&
           in(o.eye_bins, 1024, 0x1000) && in(o.eye_average, 4, 0x1000) && in(o.eye_main, 4, 0x1000) &&
           in(o.eye_second, 4, 0x1000) && in(o.eye_inverse, 4, 0x1000) && o.eye_automatic < 0x1000;
}
inline bool fog_offsets_ok(const Offsets& o) { return o.fog_glow % 4 == 0 && o.fog_glow && o.fog_glow < 0x2000; }

}  // namespace knl
#endif
