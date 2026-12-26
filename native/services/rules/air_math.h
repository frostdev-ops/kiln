// SPDX-License-Identifier: MIT
// kiln.rules' jumps in the air (PlayerRules.AirJumps and AirJumpSpeed): what the game's double jump is shown, and what
// its jump does to the count and the speed. Plain C++, host-tested (air_math_test.cpp). The server world and the player's
// prediction run these on the same replicated numbers, so they answer alike. The method is Greeneye0's Air Time's
// (MIT, Copyright (c) 2026 Greeneye0).
#pragma once
#include <cmath>
#include <cstdint>

namespace kiln_air {

// The game counts jumps in a byte; from here on the count stops going up, so a rule of this many or more never runs out
inline constexpr uint32_t kCountCeiling = 250;
// The game takes its double jump 0.2 to 0.85 s after the time it measures from (the take-off). Offered: the later of the
// last jump and half a second ago, so a jump is taken 0.2 s after the last one at the soonest and at any time later
inline constexpr int64_t kWindowBack = 500'000'000;
inline constexpr uint8_t kStateFalling = 2;  // kiln-game-value: kiln.types keen::ecs::LocomotionState
// keen::actor::JumpType 2..4: DoubleDefault, DoubleSprint, DoubleMountain
constexpr bool air_jump_type(uint8_t type) { return type >= 2 && type <= 4; }

// Jumps in the air since the ground: the first jump of a leg off the ground is the ground's (jumpCount counts it)
constexpr uint32_t used(uint8_t count) { return count > 0 ? count - 1u : 0u; }
// The jumpCount that says `value` jumps in the air were taken. 0 keeps a character that never jumped as it is
constexpr uint8_t count_for_used(uint8_t count, uint32_t value) {
    if (value == 0) return count == 0 ? 0 : 1;
    return value >= kCountCeiling - 1 ? static_cast<uint8_t>(kCountCeiling) : static_cast<uint8_t>(value + 1);
}

struct Offer {
    uint8_t count;  // the jumpCount the game's double jump is shown
    int64_t from;   // the time it measures its window from
    bool allowed;
};
// `jumps` jumps in one time in the air. Allowed: the game is shown one jump taken and an open window. Not: two taken,
// which it refuses whatever the character learned
constexpr Offer offer(uint8_t count, int64_t last_jump, int64_t now, uint32_t jumps) {
    const bool allowed = used(count) < jumps;
    const int64_t back = now > INT64_MIN + kWindowBack ? now - kWindowBack : INT64_MIN;
    return {static_cast<uint8_t>(allowed ? 1 : 2), last_jump > back ? last_jump : back, allowed};
}

// The game takes its double jump this long after the last jump at the soonest
inline constexpr int64_t kSoonest = 200'000'000;  // kiln-game-value: sigdb players/JumpStep: its own 0.2 s, checked by air_math_test
// One press of the jump and the glider together (one key bound to both): the jump's while one is left and the game would
// take it now, and the jump's too when this very step took it. A press of the glider alone never asks.
constexpr bool jump_first(uint8_t count, int64_t last_jump, int64_t now, uint32_t jumps) {
    if (last_jump == now) return true;
    return offer(count, last_jump, now, jumps).allowed && (now <= INT64_MIN + kSoonest || last_jump <= now - kSoonest);
}

// The jumpCount before the game adds one for a jump in the air: a jump out of a fall that had none before it counts as
// one in the air, and the byte never wraps
constexpr uint8_t count_before(uint8_t count) {
    if (count == 0) return 1;
    return count >= kCountCeiling ? static_cast<uint8_t>(kCountCeiling - 1) : count;
}

// The upward speed after a jump in the air (`after`, the game's `impulse` already in it): a character that was falling
// leaves it going up at least `least` m/s. 0 or less: the game's own
inline float speed_after(float after, float impulse, float least) {
    if (!(least > 0.0f) || !std::isfinite(after) || !std::isfinite(impulse)) return after;
    return after - impulse < 0.0f && after < least ? least : after;
}

}  // namespace kiln_air
