// SPDX-License-Identifier: MIT
// gate: binder raw (kiln.gate.functions: per-mod non-advanced use log limiter; plain logic, no game access)
// Portable (no Win32): compiled into kiln-core.dll (game_functions_service.cpp) and tested on Linux under ASan+UBSan
// and TSan (tests/gate_functions_test.cpp).
#pragma once

#include <algorithm>
#include <atomic>
#include <cstddef>
#include <functional>
#include <map>
#include <mutex>
#include <string>
#include <string_view>
#include <unordered_map>
#include <utility>
#include <vector>

#include "kiln_api.h"

namespace kiln::gate::game_functions {

struct NonAdvancedUseSummary {
    std::string owner_name;
    size_t count = 0;
};

inline std::string format_non_advanced_summary(std::string_view owner_name, size_t count) {
    std::string out;
    out.reserve(owner_name.size() + 128);
    out += "game_functions: ";
    out += owner_name;
    out += " uses ";
    out += std::to_string(count);
    out += " more functions of the game that may change in any Kiln release (kiln/state/hooks.json lists them).";
    return out;
}

// hooks.cpp passes "query" for h_map_json (in-memory read) and "boot" / "world" / "change" when writing
// kiln/state/hooks.json. Only state-file writes flush and log the per-mod summary lines.
inline bool phase_writes_hooks_map(const char* phase) noexcept {
    return !phase || std::string_view(phase) != "query";
}

// Per-owner-name limiter for non-advanced game-function use notices.
// The first kVerboseLimit uses per mod log one line each; later ones accumulate and emit one summary line per mod
// on the next write of kiln/state/hooks.json. Retiring all live owners for a mod resets its counter to 0 so an
// unload + reload starts fresh.
// Locking: mu_ is a leaf mutex — never calls into GameFunctionsCore, logging, or kiln.hooks while held.
class NonAdvancedUseLog {
public:
    static constexpr size_t kVerboseLimit = 8;

    bool note(KilnOwner owner, std::string_view owner_name) {
        std::lock_guard lock(mu_);
        auto it = by_name_.find(owner_name);
        if (it == by_name_.end()) {
            it = by_name_.emplace(std::string(owner_name), Entry{}).first;
        }
        if (owner != 0) {
            auto oit = owner_to_name_.find(owner);
            if (oit == owner_to_name_.end()) {
                owner_to_name_.emplace(owner, it->first);
                it->second.owners.push_back(owner);
                has_owners_.store(true, std::memory_order_release);
            } else if (oit->second != it->first) {
                if (auto prev = by_name_.find(oit->second); prev != by_name_.end()) {
                    auto& v = prev->second.owners;
                    v.erase(std::remove(v.begin(), v.end(), owner), v.end());
                }
                oit->second = it->first;
                it->second.owners.push_back(owner);
            }
        }
        if (it->second.logged < kVerboseLimit) {
            ++it->second.logged;
            return true;
        }
        ++it->second.pending;
        has_pending_.store(true, std::memory_order_release);
        return false;
    }

    std::vector<NonAdvancedUseSummary> drain_summaries() {
        if (!has_pending_.load(std::memory_order_acquire)) return {};
        std::vector<NonAdvancedUseSummary> out;
        std::lock_guard lock(mu_);
        has_pending_.store(false, std::memory_order_relaxed);
        for (auto& [name, entry] : by_name_) {
            if (entry.pending == 0) continue;
            out.push_back(NonAdvancedUseSummary{name, entry.pending});
            entry.pending = 0;
        }
        return out;
    }

    void retire(KilnOwner owner) {
        if (owner == 0 || !has_owners_.load(std::memory_order_acquire)) return;
        std::lock_guard lock(mu_);
        const auto oit = owner_to_name_.find(owner);
        if (oit == owner_to_name_.end()) return;
        const std::string name = std::move(oit->second);
        owner_to_name_.erase(oit);
        if (owner_to_name_.empty()) has_owners_.store(false, std::memory_order_relaxed);
        const auto nit = by_name_.find(name);
        if (nit == by_name_.end()) return;
        auto& owners = nit->second.owners;
        owners.erase(std::remove(owners.begin(), owners.end(), owner), owners.end());
        if (owners.empty()) by_name_.erase(nit);
    }

private:
    struct Entry {
        size_t logged = 0;
        size_t pending = 0;
        std::vector<KilnOwner> owners;
    };

    std::mutex mu_;
    std::atomic<bool> has_pending_{false};
    std::atomic<bool> has_owners_{false};
    std::map<std::string, Entry, std::less<>> by_name_;
    std::unordered_map<KilnOwner, std::string> owner_to_name_;
};

}  // namespace kiln::gate::game_functions
