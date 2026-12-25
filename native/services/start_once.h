// SPDX-License-Identifier: MIT
// Something a service does only for who uses it: the first user starts it, and it stays on. Portable (host tests).
#pragma once
#include <atomic>
#include <mutex>

namespace kiln {

class StartOnce {
public:
    // Runs start() (bool: it works) for the first caller; every caller gets its answer. Any thread. start() must not come
    // back here.
    template <class Start>
    bool run(Start&& start) {
        int state = state_.load(std::memory_order_acquire);
        if (state == kIdle) {
            const std::lock_guard lock(mutex_);
            state = state_.load(std::memory_order_relaxed);
            if (state == kIdle) {
                state = start() ? kOn : kFailed;
                state_.store(state, std::memory_order_release);
            }
        }
        return state == kOn;
    }

private:
    static constexpr int kIdle = 0, kOn = 1, kFailed = 2;
    std::mutex mutex_;
    std::atomic<int> state_{kIdle};
};

}  // namespace kiln
