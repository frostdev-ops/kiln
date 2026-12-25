// SPDX-License-Identifier: MIT
#pragma once
#include <cstddef>
#include <cstdint>

#include "services/kiln_hooks.h"

namespace kiln::hooks::chain {
inline bool checked_patch_allowed(size_t unchecked, size_t in_bytes) { return unchecked == 0 && in_bytes == 0; }
// What detour_typed_checked answers for an installation that came back `rc` with `unchecked` threads it could not
// check (or that stood in the bytes): a refusal for the threads is KILN_HOOKS_ERR_UNCHECKED, worth a later attempt; any
// other result is the installation's own.
inline KilnResult checked_install_result(KilnResult rc, uint32_t unchecked) {
    return rc != KILN_OK && unchecked != 0 ? static_cast<KilnResult>(KILN_HOOKS_ERR_UNCHECKED) : rc;
}

// A refusal for a thread is mostly over in a moment. A thread that is just ending can no longer be stopped (Windows
// answers error 5) while its object is not signalled yet, and one paused inside the bytes to replace walks out of them.
// How long the installation waits before it tries again after its refusal number `refusals` (from 1), in ms; 0: it gives
// up. 31 ms in all: an installation can run in a frame.
inline uint32_t checked_retry_wait_ms(uint32_t refusals) {
    return refusals >= 1 && refusals <= 5 ? 1u << (refusals - 1) : 0;
}

// Runs one checked installation until it is written, is refused for something other than the threads, or has no wait
// left. `attempt()` does one and says whether it was written, `threads()` how many threads the last one was refused for,
// `wait(ms)` sleeps with nothing stopped. The number of attempts made is in `attempts`.
template <class Attempt, class Threads, class Wait>
bool checked_install(Attempt&& attempt, Threads&& threads, Wait&& wait, uint32_t& attempts) {
    for (attempts = 1;; ++attempts) {
        if (attempt()) return true;
        const uint32_t ms = threads() ? checked_retry_wait_ms(attempts) : 0;
        if (!ms) return false;
        wait(ms);
    }
}
}
