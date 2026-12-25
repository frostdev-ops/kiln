// SPDX-License-Identifier: MIT
// One hosted mod's start, written down for Kiln's crash guard (kiln.start_guard, core/abi/services/kiln_start_guard.h).
// Make it right before the mod's code runs and let it go out of scope when the start returns. Without the service (an
// older kiln-core) every mod simply starts.
#pragma once

#include <algorithm>
#include <filesystem>
#include <string>
#include <vector>

#include "compat.h"
#include "services/kiln_start_guard.h"

namespace kcompat {

// The words the state files, the log and the Mods page use.
inline constexpr const char* kCrashSkippedReason = "skipped, the game may have crashed while it was starting";

// A script mod's files (its .lua and .json ones, at most 64), for StartGuard: a changed one lets it start again.
inline std::vector<std::filesystem::path> script_files(const std::filesystem::path& folder) {
    std::vector<std::filesystem::path> files;
    std::error_code ec;
    for (std::filesystem::recursive_directory_iterator it(folder, ec), end; !ec && it != end; it.increment(ec)) {
        const auto ext = it->path().extension();
        std::error_code type;
        if (it->is_regular_file(type) && (ext == ".lua" || ext == ".json")) files.push_back(it->path());
    }
    std::sort(files.begin(), files.end());
    if (files.size() > 64) files.resize(64);
    return files;
}

class StartGuard {
public:
    // kind: the engine's word ("greeneye", "emf", ...); files: the mod's DLLs, so a changed one lets it start again.
    // flags: KILN_START_HOSTS for a mod that runs other mods' starts inside its own (each with a guard of its own).
    StartGuard(const Host& host, const char* kind, const std::string& id, const std::string& name,
               const std::vector<std::filesystem::path>& files, uint32_t flags = 0) {
        api_ = host.service<KilnStartGuardApi>(KILN_START_GUARD_SERVICE, KILN_START_GUARD_VERSION);
        if (!api_) return;
        std::vector<std::string> paths;
        for (const auto& f : files)
            if (!f.empty() && paths.size() < 64) paths.push_back(path_utf8(f));
        std::vector<KilnStr> list;
        for (const auto& p : paths) list.push_back(kstr(p));
        KilnStartMod m{};
        m.size = sizeof(m);
        m.flags = flags;
        m.kind = kstr(kind);
        m.id = kstr(id);
        m.name = kstr(name);
        m.files = list.data();
        m.file_count = static_cast<uint32_t>(list.size());
        uint32_t skip = 0;
        if (api_->begin(&m, &ticket_, &skip) != KILN_OK) ticket_ = 0;
        skip_ = skip != 0;
    }
    ~StartGuard() {
        if (api_ && ticket_) api_->end(ticket_);
    }
    StartGuard(const StartGuard&) = delete;
    StartGuard& operator=(const StartGuard&) = delete;

    // True: the mod's last start never returned. Do not start it.
    bool skip() const { return skip_; }

private:
    const KilnStartGuardApi* api_ = nullptr;
    uint64_t ticket_ = 0;
    bool skip_ = false;
};

}  // namespace kcompat
