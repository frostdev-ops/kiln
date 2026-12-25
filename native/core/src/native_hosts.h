// SPDX-License-Identifier: MIT
// native.json "hosts": the field's rules, its messages, and the kiln/state/greeneye.json of a host that failed to
// start. Header-only without Win32, so the host test reaches it. Which mod hosts is decided by the loader itself
// (native_mods.cpp resolve()); the launcher decides the same in crates/kiln-manage/src/native_hosts.rs, and both are
// held to schema/fixtures/native-hosts/cases.json (the loader's side under Wine: native/spikes/proxyhost/run.py).
#pragma once

#include <cstdint>
#include <set>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

#include "nlohmann/json.hpp"

namespace kiln::native_mods::hosts {

inline bool is_valid_engine_name(std::string_view s) {
    if (s.empty() || s.size() > 32) return false;
    if (!(s[0] >= 'a' && s[0] <= 'z')) return false;
    for (size_t i = 1; i < s.size(); ++i) {
        const char c = s[i];
        if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-')) return false;
    }
    return true;
}

inline bool is_supported_engine(std::string_view engine) { return engine == "greeneye"; }

inline std::string unsupported_engine_note(std::string_view engine) {
    return "hosts: '" + std::string(engine) + "' has no effect in this Kiln version (only 'greeneye' is supported)";
}

inline std::string secondary_host_note(std::string_view engine, std::string_view winner_id,
                                       std::string_view winner_name) {
    std::string who(winner_id);
    if (!winner_name.empty() && winner_name != winner_id)
        who = std::string(winner_name) + " (" + std::string(winner_id) + ")";
    return "hosts: does not host " + std::string(engine) + " mods because " + who + " hosts them first in load order";
}

inline std::string failed_host_reason(std::string_view host_name, std::string_view why) {
    return std::string(host_name) + " was to host them and failed: " + std::string(why);
}

// Parses native.json "hosts". Absent or null -> empty list, ok.
// Invalid type, bad engine name, or duplicate entry -> returns false and sets *error.
inline bool parse_hosts(const nlohmann::json& doc, std::vector<std::string>* out, std::string* error) {
    out->clear();
    if (!doc.contains("hosts") || doc["hosts"].is_null()) return true;
    if (!doc["hosts"].is_array()) {
        if (error) *error = "\"hosts\" must be a list of engine names";
        return false;
    }
    std::set<std::string> seen;
    for (const auto& item : doc["hosts"]) {
        if (!item.is_string() || !is_valid_engine_name(item.get<std::string>())) {
            if (error) *error = "\"hosts\" holds " + item.dump() + ", not an engine name ([a-z][a-z0-9-]{0,31})";
            return false;
        }
        const std::string engine = item.get<std::string>();
        if (!seen.insert(engine).second) {
            if (error) *error = "\"hosts\" lists '" + engine + "' twice";
            return false;
        }
        out->push_back(engine);
    }
    return true;
}

// What kiln/state/greeneye.json of this start says about who has the Greeneye mods, seen from a failed host.
enum class Standing {
    None,       // no file of this start
    StoodAside, // kiln-greeneye stood aside for this host
    Handled,    // kiln-greeneye wrote its own answer without this host: it runs them, or says who does
    Host,       // the host's own file
};

// `existing`: the file's content (any JSON value; not an object = no file). A file of another process is no file, and
// neither is one written before this process began (`began_unix_ms`, 0 = unknown): under Wine the start before often
// had the same pid. A second of slack, for a host that writes its time in whole seconds.
inline Standing standing(const nlohmann::json& existing, std::string_view host_id, uint64_t pid,
                         int64_t began_unix_ms) {
    if (!existing.is_object()) return Standing::None;
    const auto text = [](const nlohmann::json& o, const char* key) {
        return o.contains(key) && o[key].is_string() ? o[key].get<std::string>() : std::string();
    };
    const bool stamped = existing.contains("pid") && existing["pid"].is_number_integer();  // unsigned too
    if (stamped && existing["pid"].get<uint64_t>() != pid) return Standing::None;
    if (began_unix_ms > 0 && existing.contains("updatedUnixMs") && existing["updatedUnixMs"].is_number() &&
        existing["updatedUnixMs"].get<double>() < static_cast<double>(began_unix_ms - 1000))
        return Standing::None;
    if (text(existing, "plugin") != "kiln-greeneye") return Standing::Host;
    if (!stamped) return Standing::None;  // kiln-greeneye always stamps its process: an unstamped file is not this start's
    if (existing.contains("hostedBy") && existing["hostedBy"].is_object() && text(existing["hostedBy"], "id") == host_id)
        return Standing::StoodAside;
    return Standing::Handled;
}

// Builds format-1 kiln/state/greeneye.json when the selected native host failed at load or init. `existing`: what
// this start had written there (kiln-greeneye's stood-aside list, or the host's own), else null and the profile's mods.
inline nlohmann::json build_failed_host_greeneye_json(
    const nlohmann::json* existing, const std::vector<std::pair<std::string, std::string>>& profile_mods,
    std::string_view host_id, std::string_view host_name, std::string_view side, uint64_t pid,
    int64_t updated_unix_ms, std::string_view failure_why) {
    using nlohmann::json;
    const std::string shown = host_name.empty() ? std::string(host_id) : std::string(host_name);
    const std::string msg = failed_host_reason(shown, failure_why);

    json mods = json::array();
    if (existing && existing->is_object() && existing->contains("mods") && (*existing)["mods"].is_array()) {
        for (auto entry : (*existing)["mods"]) {
            if (!entry.is_object()) continue;
            const std::string st = entry.contains("status") && entry["status"].is_string()
                                       ? entry["status"].get<std::string>()
                                       : std::string();
            // switched off, wrong side or a bad manifest stays what it was: the host's failure is not why
            if (st != "disabled" && st != "skipped" && st != "rejected") {
                entry["status"] = "failed";
                entry["reason"] = msg;
            }
            mods.push_back(std::move(entry));
        }
    } else {
        for (const auto& [id, folder] : profile_mods) {
            mods.push_back({{"id", id},
                            {"name", id},
                            {"origin", "profile"},
                            {"status", "failed"},
                            {"reason", msg},
                            {"folder", folder}});
        }
    }
    size_t failed_count = 0;
    for (const auto& entry : mods) {
        if (entry.is_object() && entry.contains("status") && entry["status"].is_string() &&
            entry["status"].get<std::string>() == "failed") {
            ++failed_count;
        }
    }

    return json{
        {"format", 1},
        {"plugin", std::string(host_id)},
        {"hostName", shown},
        {"hostedBy", {{"id", std::string(host_id)}, {"name", shown}}},
        {"side", std::string(side)},
        {"status", "failed"},
        {"hostFailed", true},
        {"pid", pid},
        {"started", 0},
        {"failed", failed_count},
        {"steppedAside", false},
        {"steppedAsideReason", ""},
        {"reason", msg},
        {"error", msg},
        {"updatedUnixMs", updated_unix_ms},
        {"mods", std::move(mods)},
    };
}

}  // namespace kiln::native_mods::hosts
