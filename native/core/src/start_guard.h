// SPDX-License-Identifier: MIT
// The crash guard of this process (rules: start_guard_model.h; the service: abi/services/kiln_start_guard.h).
#pragma once

#include "start_guard_model.h"

namespace kiln::start_guard {

// A world that would lose things of these mods without them ("" for none): Env::kept_by.
using KeptBy = std::function<std::string(const std::string& kind, const std::vector<std::string>& ids)>;

// At boot, once the side is known and before any mod's code runs: looks at what the last run left, and from here on notes a
// crash of this process that nobody handles.
void init(bool server, KeptBy kept_by);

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
    bool skip() const { return why_ != Why::None; }
    const char* reason() const { return reason_of(why_); }  // when it is skipped

private:
    uint64_t ticket_ = 0;
    Why why_ = Why::None;
};

}  // namespace kiln::start_guard
