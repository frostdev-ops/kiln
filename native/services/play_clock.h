// SPDX-License-Identifier: MIT
// How long the server's world has been stepping, in milliseconds, for limits that are meant in seconds (0.2.0-dev.33.31).
// A count of steps is no measure of that: a server makes 25 to 60 of them a second, so "10 s" counted as 250 steps was
// 4.2 s. Each tick() adds the time since the one before, at most kStepMs, a dedicated server's step: a limit is the real
// time on a server that steps faster than that, and on a slower one still the 25 steps for each second it always was, so
// it is shorter for nobody. A server that stood still (a save, a load) uses up one step of a limit. One clock per DLL.
#pragma once
#include <atomic>
#include <chrono>
#include <cstdint>

namespace kiln {
struct PlayClock {
    static constexpr uint64_t kStepMs = 40;
    static uint64_t steady_ms() {
        using namespace std::chrono;
        return static_cast<uint64_t>(duration_cast<milliseconds>(steady_clock::now().time_since_epoch()).count());
    }
    uint64_t (*now)() = &steady_ms;  // tests set their own
    // The world's steps, before a limit is looked at. More than once a step does no harm.
    void tick() {
        const uint64_t t = now(), was = last_.exchange(t);
        if (was && t > was) ms_.fetch_add(t - was < kStepMs ? t - was : kStepMs);
    }
    uint64_t ms() const { return ms_.load(); }  // any thread

private:
    std::atomic<uint64_t> last_{0}, ms_{0};
};
inline PlayClock play_clock;
}  // namespace kiln
