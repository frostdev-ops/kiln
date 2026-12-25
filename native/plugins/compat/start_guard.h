// SPDX-License-Identifier: MIT
// One hosted mod's start, written down for Kiln's crash guard (kiln.start_guard, core/abi/services/kiln_start_guard.h).
// Make it right before the mod's code runs and let it go out of scope when the start returns. Without the service (an
// older kiln-core) every mod simply starts. It needs no compat.h, so a plugin (or its host test) without it can use it.
#pragma once

#include <algorithm>
#include <cstring>
#include <filesystem>
#include <string>
#include <vector>

#include "kiln_api.h"
#include "services/kiln_start_guard.h"

namespace kcompat {

// Why a mod is skipped, in the words the state files, the log and the Mods page use (begin's *skip).
inline constexpr const char* kCrashedReason = "skipped, the game crashed while it was starting";
inline constexpr const char* kCutOffReason = "skipped, its start was cut off twice (the game crashed, was closed or was ended)";
// `reason` is one of them.
inline bool crash_skipped(const std::string& reason) { return reason == kCrashedReason || reason == kCutOffReason; }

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
    // host: a plugin's kcompat::Host (compat.h). kind: the engine's word ("greeneye", "emf", ...); files: the mod's DLLs,
    // so a changed one lets it start again. flags: KILN_START_HOSTS for a mod that runs other mods' starts inside its
    // own (each with a guard of its own).
    template <class Hosting>
    StartGuard(const Hosting& host, const char* kind, const std::string& id, const std::string& name,
               const std::vector<std::filesystem::path>& files, uint32_t flags = 0)
        : api_(host.template service<KilnStartGuardApi>(KILN_START_GUARD_SERVICE, KILN_START_GUARD_VERSION)) {
        begin(kind, id, name, files, flags);
    }
    // The same from the core's API table.
    StartGuard(const KilnApi* core, const char* kind, const std::string& id, const std::string& name,
               const std::vector<std::filesystem::path>& files, uint32_t flags = 0)
        : api_(table(core)) {
        begin(kind, id, name, files, flags);
    }
    ~StartGuard() {
        if (api_ && ticket_) api_->end(ticket_);
    }
    StartGuard(const StartGuard&) = delete;
    StartGuard& operator=(const StartGuard&) = delete;

    // True: do not start the mod. reason(): why, in the words above ("" when it starts).
    bool skip() const { return skip_ != 0; }
    const char* reason() const {
        return !skip_ ? "" : skip_ == KILN_START_SKIPPED_CUT_OFF ? kCutOffReason : kCrashedReason;
    }

private:
    static KilnStr str(const std::string& s) { return KilnStr{s.data(), s.size()}; }
    static const KilnStartGuardApi* table(const KilnApi* core) {
        if (!core || !core->service) return nullptr;
        const KilnStr name{KILN_START_GUARD_SERVICE, std::strlen(KILN_START_GUARD_SERVICE)};
        const auto* t = static_cast<const KilnStartGuardApi*>(core->service(name, KILN_START_GUARD_VERSION));
        return t && t->header.size >= sizeof(KilnStartGuardApi) ? t : nullptr;
    }
    // UTF-8; a name that is not text is left out of the fingerprint.
    static std::string utf8(const std::filesystem::path& p) {
        try {
            const auto u = p.u8string();
            return std::string(u.begin(), u.end());
        } catch (...) {
            return {};
        }
    }
    void begin(const char* kind, const std::string& id, const std::string& name,
               const std::vector<std::filesystem::path>& files, uint32_t flags) {
        if (!api_) return;
        std::vector<std::string> paths;
        for (const auto& f : files)
            if (paths.size() < 64)
                if (std::string path = utf8(f); !path.empty()) paths.push_back(std::move(path));
        std::vector<KilnStr> list;
        for (const auto& p : paths) list.push_back(str(p));
        const std::string engine = kind;
        KilnStartMod m{};
        m.size = sizeof(m);
        m.flags = flags;
        m.kind = str(engine);
        m.id = str(id);
        m.name = str(name);
        m.files = list.data();
        m.file_count = static_cast<uint32_t>(list.size());
        if (api_->begin(&m, &ticket_, &skip_) != KILN_OK) ticket_ = 0, skip_ = 0;
    }

    const KilnStartGuardApi* api_ = nullptr;
    uint64_t ticket_ = 0;
    uint32_t skip_ = 0;
};

}  // namespace kcompat
