// SPDX-License-Identifier: MIT
// The crash guard of this process (rules: start_guard_model.h; the service: abi/services/kiln_start_guard.h).
#pragma once

#include "start_guard_model.h"

namespace kiln::start_guard {

// At boot, once the side is known and before any mod's code runs: looks at what the last run left.
void init(bool server);

// kiln.start_guard.
const void* table();

// Kiln stops the start itself (kiln.boot's hold, a stop a service asked for): nothing that is starting is blamed.
void abandon();

// What this side skips now.
std::vector<Skipped> skipped();

// One mod's start for the core's own loaders: written down on construction, gone when it leaves scope.
class Start {
public:
    explicit Start(const Subject& mod);
    ~Start();
    Start(const Start&) = delete;
    Start& operator=(const Start&) = delete;
    bool skip() const { return skip_; }

private:
    uint64_t ticket_ = 0;
    bool skip_ = false;
};

}  // namespace kiln::start_guard
