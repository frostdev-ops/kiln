// SPDX-License-Identifier: MIT
// kiln.rules' updrafts per flight (PlayerRules.UpdraftsPerFlight): what the game's updraft test is told and how the
// updrafts of one flight are counted. Plain C++, host-tested (updraft_math_test.cpp). The server world and the player's
// prediction both count by the tick's own time, so a replayed tick counts once. The method is Greeneye0's Air Time's
// (MIT, Copyright (c) 2026 Greeneye0).
#pragma once
#include <cstdint>
#include <cstring>

namespace kiln_updraft {

inline constexpr uint8_t kSpentBit = 0x40;  // kiln-game-value: kiln.types keen::ecs::LocomotionFlags.IsUpdraftDepleted
inline constexpr uint16_t kTriggerJump = 10;      // kiln-game-value: kiln.types keen::actor::ActionSequenceTrigger
inline constexpr uint16_t kTriggerExternal = 24;  // kiln-game-value: kiln.types keen::actor::ActionSequenceTrigger (ExternalAbortAndOverride)
inline constexpr uint8_t kInputJump = 32;  // kiln-game-value: kiln.types keen::actor::ActionSequenceInput
// The soonest one updraft starts after the last (as Air Time)
inline constexpr int64_t kSpacing = 1'000'000'000;
inline constexpr int kRecent = 4;

// The updrafts since the game last said none was used: how many, and when the newest of them started
struct Flight {
    uint32_t count = 0;
    int64_t recent[kRecent] = {};  // start times, newest first; `kept` of them count
    int kept = 0;
};

// The starts at `now` or later: a replayed (earlier) tick does not see what came after it
constexpr uint32_t later(const Flight& f, int64_t now) {
    uint32_t n = 0;
    for (int i = 0; i < f.kept; ++i)
        if (f.recent[i] >= now) ++n;
    return n;
}

// Within kSpacing after a start
constexpr bool too_soon(const Flight& f, int64_t now) {
    for (int i = 0; i < f.kept; ++i)
        if (f.recent[i] < now) return static_cast<uint64_t>(now) - static_cast<uint64_t>(f.recent[i]) < kSpacing;
    return false;
}

struct Decision {
    bool allowed;  // the game's test is told "not used up"
    bool repeat;   // the game itself would not start this one
};

// `spent`: the game's own flag. Clear means the game has had none since it last gave the updraft back (the ground):
// the count starts over. Set means at least one, whoever set it
constexpr Decision decide(Flight& f, bool spent, int64_t now, uint32_t limit) {
    if (too_soon(f, now)) return {false, spent};
    if (!spent) {
        f = Flight{};
        return {limit > 0, false};
    }
    uint32_t used = f.count - later(f, now);
    if (used == 0) used = 1;
    return {used < limit, true};
}

// One updraft started at `now`. The same tick again records nothing
constexpr void record(Flight& f, int64_t now) {
    int at = 0;
    while (at < f.kept && f.recent[at] > now) ++at;
    if (at < f.kept && f.recent[at] == now) return;
    if (f.count != UINT32_MAX) ++f.count;
    if (at == kRecent) return;
    for (int i = (f.kept < kRecent ? f.kept : kRecent - 1); i > at; --i) f.recent[i] = f.recent[i - 1];
    f.recent[at] = now;
    if (f.kept < kRecent) ++f.kept;
}

// The pushes waiting on a character (keen::ecs::Impulse.impulses, four ImpulseData): where the fields are in the
// component. The updraft's lift is a few of them, straight up and kept alive by hang gliding.
struct Lifts {
    uint32_t base = 0, stride = 0;  // the first ImpulseData in the component; one ImpulseData's size
    uint32_t impulse = 0, mask = 0;  // in an ImpulseData: the float3 impulse; the keepAliveMask (u64)
};
inline constexpr uint32_t kImpulses = 4;

// How many of `component`'s (size bytes) pushes are an updraft's: straight up and kept alive by exactly `hanging`. With
// `take` each of them is emptied, the way the game empties one that ran out.
inline uint32_t lifts(uint8_t* component, uint64_t size, const Lifts& at, uint64_t hanging, bool take) {
    uint32_t n = 0;
    if (!component || !hanging || at.stride < 16 || at.impulse + 12u > at.stride || at.mask + 8u > at.stride) return 0;
    for (uint32_t i = 0; i < kImpulses; ++i) {
        const uint64_t off = at.base + static_cast<uint64_t>(i) * at.stride;
        if (off + at.stride > size) break;
        uint8_t* one = component + off;
        float v[3];
        uint64_t mask = 0;
        std::memcpy(v, one + at.impulse, sizeof v);
        std::memcpy(&mask, one + at.mask, sizeof mask);
        if (mask != hanging || v[0] != 0.0f || v[2] != 0.0f || !(v[1] > 0.0f)) continue;
        ++n;
        if (take) std::memset(one, 0, at.stride);
    }
    return n;
}

}  // namespace kiln_updraft
