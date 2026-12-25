// SPDX-License-Identifier: MIT
// The boosted glider's step, "like a plane" (docs/kiln/services/rules.md, "Gliding"). Plain math: no Windows, no game
// memory, so glide_math_test.cpp runs it on the build machine (native/services/rules/test-glide-math.sh).
//
// After the game's own glide step (its thrust along the glider's heading and its drag), a player with GLIDE_BOOST flies
// along a path that keeps the glider's heading (the game turns it as it always does) and takes its pitch from the
// movement stick, like a plane's stick (the mouse stays free: the camera never pitches the path):
//  - holding back (S: the stick's forward axis below 0) pitches up toward kMaxClimbPitch, holding forward (W) pitches
//    down toward kMaxDivePitch, neither returns to level (the altitude holds); an analog stick pitches in proportion;
//  - the pitch moves toward that target at kPitchRate at most, from the pitch of the velocity the step starts with (the
//    replicated state the server and the player's prediction share, so no per-player ramp state exists);
//    lift offsets the current target, not an assumed previous step's velocity; hard caps and the game handoff win;
//  - on a build without the stick (Step.has_stick false) the pitch comes from the camera as before (stick_pitch is not
//    used, path_pitch is);
//  - the speed along the path changes by gravity's share of it (-g x sin pitch): climbing costs speed, diving gives it
//    (an energy trade), plus the thrust while sprint is held (up to max_speed; a dive's speed stays), minus the coast
//    while faster than the path's own glide speed (the game's when level or climbing, more in a dive: up to
//    kDiveFactor x max_speed straight down);
//  - camera fallback only: a view within kLevelBand of level is level flight (the altitude holds);
//  - the climb rate never passes `climb` (0: the path never climbs);
//  - once the path is no faster than the game's own glide (letting go, or a climb that ran out of speed), the game's
//    glide stands again: releasing everything settles into a normal glide.
// Since 0.2.0-dev.32.17 a Creative player's boost strength (Kiln.Rules: x1 to x50) multiplies the boost's values before
// they get here, so max_speed may pass kSpeedLimit, up to kBoostSpeedLimit: only with KILN_RULES_GLIDE_STRENGTH, since
// rules.cpp's store holds every other caller's to kSpeedLimit as before. A boost no faster than kSpeedLimit (every boost
// at strength 1) steps exactly as before: dive_limit keeps the old formula there.
#pragma once

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>

namespace kiln_glide {

struct Params {
    float thrust = 0.0f;     // m/s^2 along the path while sprint is held
    float max_speed = 0.0f;  // m/s: the thrust's cap (a dive goes on to kDiveFactor x this)
    float lift = 0.0f;       // m/s^2 upward while sprint is held
    float coast = 0.0f;      // m/s^2: without sprint, how fast a faster-than-the-game glide slows (0 = the game's drag)
    float climb = 0.0f;      // m/s: the highest climb rate (0 = never climbs)
    bool hold_altitude = false;  // glide sink 0: the game's own glide does not sink while the glider is not pointing down
    // The shape (shape_step; each 0 = none, as before)
    float min_speed = 0.0f;    // m/s over the ground: the glider is not slower than this
    float dive_thrust = 0.0f;  // m/s^2 along the path while the glider dives
    float dive_max = 0.0f;     // m/s: what dive_thrust goes up to (0 = dive_limit(max_speed))
};

struct Step {
    float v0[3] = {};       // velocity before the game's glide step
    float v[3] = {};        // after it
    float heading[3] = {};  // the glider's forward (unit)
    float view[3] = {};     // the camera's forward, or all 0 when unknown (the heading's pitch then)
    float stick[2] = {};    // the movement stick (x right, y forward: W +1, S -1), when has_stick
    bool has_stick = false;  // the stick is known on this build: it sets the pitch (else the camera does)
    float dt = 0.0f;        // s
    bool boost = false;     // sprint held
};

enum class Result { Game, Plane };

constexpr float kGravity = 9.81f;         // m/s^2, for the energy trade
constexpr float kLevelBand = 0.08f;       // |sin pitch| of the view below this: level flight
constexpr float kMaxClimbPitch = 0.866f;  // the path climbs at 60 degrees at most
constexpr float kDiveFactor = 2.0f;       // a dive without the thrust gains up to this x max_speed
constexpr float kSpeedLimit = 120.0f;     // m/s, any path speed at strength 1 (a dive's top, whatever max_speed)
constexpr float kBoostSpeedLimit = 1750.0f;  // m/s, any path speed: x50 (the top strength) today's 35 m/s boost
constexpr float kMaxDivePitch = 0.866f;   // stick: the path dives at 60 degrees at most
constexpr float kPitchRate = 0.8f;        // stick: rad/s, how fast the path's pitch follows the stick (60 deg in 1.3 s)
constexpr float kStickDeadZone = 0.2f;    // stick: |forward axis| below this is centred (an analog stick's drift)
constexpr float kMaxStep = 0.25f;         // s: the same budget as the glide wrapper
constexpr float kDiveNose = 0.259f;       // shape: the nose's forward this far below level (sin 15 deg) is a dive
constexpr float kFloorAccel = 15.0f;      // shape: m/s^2, how fast the lowest speed is reached
constexpr float kFloorFullFall = 9.0f;    // shape: up to this fall (m/s) the lowest speed holds in full
constexpr float kFloorNoFall = 15.0f;     // shape: from this fall on it is off (a steep dive keeps its shape)
constexpr float kStopped = 0.1f;          // shape: m/s over the ground; a glider this slow has hit something

// A dive's top speed for a boost capped at `cap` m/s: up to kDiveFactor x cap, at most kSpeedLimit, as before strength;
// a boost faster than kSpeedLimit (a strength over 1) dives no faster than its own cap.
inline float dive_limit(float cap) { return cap <= kSpeedLimit ? std::min(kSpeedLimit, std::max(cap, kDiveFactor * cap)) : cap; }

// The same with the dive thrust's own cap: a rule's dive_max over dive_limit(cap) raises the path's dive top with it, so
// the next step does not cut what the dive thrust added.
inline float dive_top_of(const Params& p, float cap) {
    const float own = dive_limit(cap);
    return std::isfinite(p.dive_max) && p.dive_max > own ? std::min(p.dive_max, kBoostSpeedLimit) : own;
}

inline float len3(const float* a) { return std::sqrt(a[0] * a[0] + a[1] * a[1] + a[2] * a[2]); }
inline bool finite3(const float* a) { return std::isfinite(a[0]) && std::isfinite(a[1]) && std::isfinite(a[2]); }

// The path's pitch (sine) from the view: level within the band, the rest stretched so it stays continuous; never
// steeper upward than kMaxClimbPitch.
inline float path_pitch(const Step& s) {
    const float vl = len3(s.view);
    float y = vl > 0.5f && vl < 2.0f ? s.view[1] / vl : s.heading[1];
    if (!std::isfinite(y)) return 0.0f;
    y = std::clamp(y, -1.0f, 1.0f);
    const float a = std::fabs(y);
    if (a <= kLevelBand) return 0.0f;
    y = std::copysign((a - kLevelBand) / (1.0f - kLevelBand), y);
    return std::min(y, kMaxClimbPitch);
}

// The stick a boosted glider pitches by: PlayerInput's movement stick as pressed, centred while a mod holds Movement
// (players.action_hold_movement). The hold clears the move the game's control program makes of the stick (`move_z`, its
// forward axis in ActorInput) and leaves the stick itself. A move of 0 alone is no hold: the game also caps a forward
// that was held when the glider opened at 0, until the stick has been let go once in this glide (`dive_ready`, the byte
// of DynamicLocomotion that says so), and a boosted glider dives by that forward. While a hold is on, the game takes the
// cleared move for a stick let go and sets dive_ready in the same step. Null where a build does not have the two: the
// stick as pressed.
inline void plane_stick(const float pressed[2], const float* move_z, const uint8_t* dive_ready, float out[2]) {
    const bool held = move_z && dive_ready && *move_z == 0.0f && *dive_ready != 0;
    out[0] = pressed[0];
    out[1] = held ? 0.0f : pressed[1];
}

// Where plane_stick's values are; the last three are all known or all -1
struct StickPlaces {
    int64_t stick = -1;       // PlayerInput: fromClient.movementStick (float2, y forward)
    int64_t move_z = -1;      // ActorInput: the forward axis of the move the control program made of it
    int64_t motion = -1;      // the glide step's iterator: DynamicLocomotion*
    int64_t dive_ready = -1;  // DynamicLocomotion: u8, 1 once the stick has been let go in this glide
};
// The stick for the plane's pitch, from the glide step's iterator, its PlayerInput and its ActorInput (null = none)
inline void read_plane_stick(const StickPlaces& at, const uint8_t* it, const uint8_t* input, const uint8_t* actor_input,
                             float out[2]) {
    float pressed[2], move = 0.0f;
    std::memcpy(pressed, input + at.stick, sizeof pressed);
    const uint8_t* motion = nullptr;
    if (actor_input && at.motion >= 0) std::memcpy(&motion, it + at.motion, sizeof motion);
    if (motion) std::memcpy(&move, actor_input + at.move_z, sizeof move);
    plane_stick(pressed, motion ? &move : nullptr, motion ? motion + at.dive_ready : nullptr, out);
}

// The path's pitch (sine) from the stick, ramped from the actual incoming velocity. A previous lift impulse cannot be
// inferred from today's sprint bit, dt or rules (and the climb/speed caps may have removed it). Instead, the current
// lift offsets the target's vertical velocity at this step's path speed; it never accumulates as extra pitch state.
// Non-finite stick values count as centred. `speed` and `lift` are zero for the unlifted energy-trade path.
inline float stick_pitch(const Step& s, float lift, float speed = 0.0f) {
    float y = s.stick[1];
    if (!std::isfinite(y) || !std::isfinite(s.stick[0])) y = 0.0f;
    y = std::clamp(y, -1.0f, 1.0f);
    const float a = std::fabs(y);
    const float k = a <= kStickDeadZone ? 0.0f : (a - kStickDeadZone) / (1.0f - kStickDeadZone);
    const float max_up = std::asin(kMaxClimbPitch), max_down = std::asin(kMaxDivePitch);
    float target = y < 0.0f ? k * max_up : -k * max_down;  // back (S) climbs, forward (W) dives
    const float dt = std::clamp(s.dt, 0.0f, kMaxStep);
    if (s.boost && lift > 0.0f && std::isfinite(lift) && speed > 1e-3f && std::isfinite(speed)) {
        target = std::atan2(std::sin(target) * speed + lift * dt, std::cos(target) * speed);
        target = std::clamp(target, -max_down, max_up);
    }
    float cur = 0.0f;
    const float horizontal = std::hypot(s.v0[0], s.v0[2]);
    if (std::hypot(horizontal, s.v0[1]) > 1e-3f)
        cur = std::atan2(s.v0[1], horizontal);
    const float step = kPitchRate * dt;
    // Arrive at the exact target, including zero, rather than leaving cancellation residue at analog targets.
    const float next = std::fabs(target - cur) <= step ? target : cur + std::copysign(step, target - cur);
    if (!std::isfinite(next)) return 0.0f;
    return std::clamp(std::sin(next), -kMaxDivePitch, kMaxClimbPitch);
}

// The game's glide, with the altitude hold when asked (as before the plane: unless the glider points down).
inline Result game_glide(const Step& s, const Params& p, float out[3]) {
    out[0] = s.v[0], out[1] = s.v[1], out[2] = s.v[2];
    if (p.hold_altitude && s.heading[1] > -0.2f && out[1] < 0.0f) out[1] = 0.0f;
    return Result::Game;
}

// out = the velocity to use. Non-finite input never builds a path (the game's velocity stands).
inline Result plane_step(const Step& input, const Params& p, float out[3]) {
    Step s = input;
    if (!finite3(s.v0) || !finite3(s.v) || !finite3(s.heading) || !(s.dt > 0.0f) || !std::isfinite(s.dt))
        return game_glide(s, p, out);
    s.dt = std::min(s.dt, kMaxStep);
    if (!s.boost && !(p.coast > 0.0f)) return game_glide(s, p, out);  // coast 0: the game's drag after a boost
    // horizontal direction: the glider's heading (else the view's, else the motion's)
    float hx = s.heading[0], hz = s.heading[2];
    float hl = std::sqrt(hx * hx + hz * hz);
    if (hl < 1e-3f) hx = s.view[0], hz = s.view[2], hl = std::sqrt(hx * hx + hz * hz);
    if (hl < 1e-3f || !std::isfinite(hl)) hx = s.v0[0], hz = s.v0[2], hl = std::sqrt(hx * hx + hz * hz);
    if (hl < 1e-3f || !std::isfinite(hl)) hx = 0.0f, hz = 1.0f, hl = 1.0f;
    hx /= hl, hz /= hl;
    const float sp = s.has_stick ? stick_pitch(s, 0.0f) : path_pitch(s);
    // the game's own glide speed: its horizontal speed after its step (its thrust and drag set that; the vertical part
    // is ours from the last step, or the game's sink)
    const float s0 = len3(s.v0), sg = std::sqrt(s.v[0] * s.v[0] + s.v[2] * s.v[2]);
    const float cap = std::min(std::max(0.0f, p.max_speed), kBoostSpeedLimit);
    const float dive_top = dive_top_of(p, cap);
    // the coast slows only what is over this path's own glide speed: the game's when level or climbing, more the steeper
    // the dive (up to dive_top straight down), so a dive gains speed and settles at a speed for its angle
    const float settle = sp < 0.0f ? sg + (dive_top - sg) * -sp : sg;
    float a = -kGravity * sp;
    if (s.boost) a += std::max(0.0f, p.thrust);
    else if (s0 > settle) a -= p.coast;
    float speed = s0 + a * s.dt;
    if (s.boost) speed = std::min(speed, std::max(s0, cap));  // the thrust only up to its cap; a dive's speed stays
    speed = std::min(speed, dive_top);
    if (!(speed > sg)) return game_glide(s, p, out);  // no faster than the game's own glide: the game glides
    const float final_pitch = s.has_stick ? stick_pitch(s, p.lift, speed) : sp;
    const float c = std::sqrt(std::max(0.0f, 1.0f - final_pitch * final_pitch));
    out[0] = hx * c * speed;
    out[1] = final_pitch * speed;
    out[2] = hz * c * speed;
    if (!s.has_stick && s.boost && p.lift > 0.0f) out[1] += p.lift * s.dt;
    out[1] = std::min(out[1], std::max(0.0f, p.climb));
    if (!finite3(out)) return game_glide(s, p, out);
    // Lift changes the speed as well as the climb rate. Apply the speed budget to the final vector too, keeping
    // speed already earned in a dive but never letting the boost (including lift) add speed beyond its cap.
    const float limit = s.boost ? std::min(dive_top, std::max(s0, cap)) : dive_top;
    const float final_speed = len3(out);
    if (!std::isfinite(final_speed)) return game_glide(s, p, out);
    if (final_speed > limit) {
        const float scale = limit / final_speed;
        for (int i = 0; i < 3; ++i) out[i] *= scale;
    }
    return Result::Plane;
}

// GlideBoost's shape over the finished step (out: the velocity after the game's glide and Kiln's boost): extra speed in
// a dive (dive_thrust, up to dive_max), then the lowest speed over the ground (min_speed). It only ever adds speed, and
// has no state of its own: the step's start and end velocity and the nose decide, so the server and the player's
// prediction step alike. true: out changed.
inline bool shape_step(const Step& s, const Params& p, float out[3]) {
    if (!finite3(s.v0) || !finite3(s.heading) || !finite3(out) || !(s.dt > 0.0f) || !std::isfinite(s.dt)) return false;
    const float dt = std::min(s.dt, kMaxStep);
    float v[3] = {out[0], out[1], out[2]};
    bool changed = false;
    if (p.dive_thrust > 0.0f && std::isfinite(p.dive_thrust) && s.heading[1] < -kDiveNose && v[1] < 0.0f) {
        const float cap = std::isfinite(p.max_speed) ? std::clamp(p.max_speed, 0.0f, kBoostSpeedLimit) : 0.0f;
        const float top = std::isfinite(p.dive_max) && p.dive_max > 0.0f ? std::min(p.dive_max, kBoostSpeedLimit)
                                                                         : dive_limit(cap);
        const float now = len3(v);
        // from the faster of the step's start and its end: the game's drag alone would eat the gain every step
        const float want = std::min(std::max(now, len3(s.v0)) + p.dive_thrust * dt, top);
        if (now > kStopped && want > now) {
            for (float& x : v) x *= want / now;
            changed = true;
        }
    }
    if (p.min_speed > 0.0f && std::isfinite(p.min_speed)) {
        const float now = std::hypot(v[0], v[2]);
        if (now > kStopped) {
            const float fade = std::clamp((v[1] + kFloorNoFall) / (kFloorNoFall - kFloorFullFall), 0.0f, 1.0f);
            const float floor = std::min(p.min_speed, kBoostSpeedLimit) * fade;
            const float want = std::min(floor, std::max(now, std::hypot(s.v0[0], s.v0[2])) + kFloorAccel * dt);
            if (want > now) {
                v[0] *= want / now;
                v[2] *= want / now;
                changed = true;
            }
        }
    }
    if (!changed || !finite3(v)) return false;
    out[0] = v[0], out[1] = v[1], out[2] = v[2];
    return true;
}

}  // namespace kiln_glide
