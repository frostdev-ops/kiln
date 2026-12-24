// SPDX-License-Identifier: MIT
// Per-file "when" / "unless" condition evaluation for skills/*.json (1.0, kiln#389).
// Evaluates general conditions over any mod Kiln knows across every loader (id, optional loader/engine,
// optional SemVer version range, optional installed-only flag), loader shorthands (shroudforgeMod,
// kilnMod, emlMod, emfMod, nativeMod), and optional process side ("client" | "server").
//
// Portable header-only C++20: host-tested by native/services/skills/tests/test_file_conditions.cpp.
#pragma once
#include <algorithm>
#include <cctype>
#include <string>
#include <string_view>
#include <vector>

#include "../../core/src/native_mods_semver.h"
#include "nlohmann/json.hpp"

namespace kiln::skills::conditions {

struct ModRecord {
    std::string id;
    std::string loader;
    std::string version;
    bool installed = true;
    bool enabled = false;
    std::vector<std::string> aliases;
};

struct Result {
    bool valid = true;
    bool matched = true;
    bool had_conditions = false;
    std::string summary;  // human-readable explanation for kiln.log
};

namespace detail {

inline std::string lower_ascii(std::string_view s) {
    std::string out(s);
    for (char& c : out)
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c + ('a' - 'A'));
    return out;
}

inline bool iequals(std::string_view a, std::string_view b) {
    if (a.size() != b.size()) return false;
    for (size_t i = 0; i < a.size(); ++i)
        if (std::tolower(static_cast<unsigned char>(a[i])) != std::tolower(static_cast<unsigned char>(b[i]))) return false;
    return true;
}

inline bool is_known_loader(std::string_view s) {
    static constexpr std::string_view kLoaders[] = {
        "kiln", "native", "plugin", "emf", "eml", "shroudforge", "set",
        "greeneye", "flame", "shroudtopia", "enshwick", "shroudlink", "ember", "dllmod",
    };
    for (auto l : kLoaders)
        if (iequals(s, l)) return true;
    return false;
}

inline bool matches_mod_id(const ModRecord& m, std::string_view id) {
    if (iequals(m.id, id)) return true;
    for (const auto& a : m.aliases)
        if (iequals(a, id)) return true;
    return false;
}

struct Clause {
    std::string mod_id;
    std::string loader;      // empty = any loader
    std::string version_raw; // empty = any version
    bool has_range = false;
    kiln::semver::Range range;
    bool installed_only = false;
    std::string side;        // "", "client", or "server"
};

inline std::string describe_clause(const Clause& c) {
    std::string s;
    if (!c.mod_id.empty()) {
        if (!c.loader.empty()) s += c.loader + ":";
        s += c.mod_id;
        if (!c.version_raw.empty()) s += " " + c.version_raw;
        if (c.installed_only) s += " (installed)";
    }
    if (!c.side.empty()) {
        if (!s.empty()) s += ", ";
        s += "side=" + c.side;
    }
    return s;
}

inline bool parse_clause(const nlohmann::json& o, Clause* out, std::string* err) {
    if (!o.is_object()) {
        *err = "condition entry must be a JSON object";
        return false;
    }
    Clause c;
    auto take_shorthand = [&](const char* key, const char* loader) -> bool {
        if (!o.contains(key)) return true;
        if (!o[key].is_string() || o[key].get<std::string>().empty()) {
            *err = std::string("\"") + key + "\" must be a non-empty mod id string";
            return false;
        }
        if (!c.mod_id.empty()) {
            *err = "condition names more than one mod key";
            return false;
        }
        c.loader = loader;
        c.mod_id = o[key].get<std::string>();
        return true;
    };

    static constexpr const char* kKnownKeys[] = {
        "mod", "loader", "engine", "version", "installed", "side",
        "shroudforgeMod", "kilnMod", "emlMod", "emfMod", "nativeMod",
    };
    for (const auto& [k, _] : o.items()) {
        bool ok = false;
        for (const char* allowed : kKnownKeys) ok |= (k == allowed);
        if (!ok) {
            *err = "unknown condition field \"" + k + "\"";
            return false;
        }
    }

    if (o.contains("mod")) {
        if (!o["mod"].is_string() || o["mod"].get<std::string>().empty()) {
            *err = "\"mod\" must be a non-empty string";
            return false;
        }
        std::string raw = o["mod"].get<std::string>();
        const size_t colon = raw.find(':');
        if (colon != std::string::npos && colon > 0 && colon + 1 < raw.size() && is_known_loader(raw.substr(0, colon))) {
            c.loader = lower_ascii(raw.substr(0, colon));
            c.mod_id = raw.substr(colon + 1);
        } else {
            c.mod_id = std::move(raw);
        }
    }
    if (!take_shorthand("shroudforgeMod", "shroudforge")) return false;
    if (!take_shorthand("kilnMod", "kiln")) return false;
    if (!take_shorthand("emlMod", "eml")) return false;
    if (!take_shorthand("emfMod", "emf")) return false;
    if (!take_shorthand("nativeMod", "native")) return false;

    for (const char* lk : {"loader", "engine"}) {
        if (!o.contains(lk)) continue;
        if (!o[lk].is_string() || o[lk].get<std::string>().empty()) {
            *err = std::string("\"") + lk + "\" must be a non-empty loader name";
            return false;
        }
        const std::string l = lower_ascii(o[lk].get<std::string>());
        if (!is_known_loader(l)) {
            *err = "unknown loader \"" + l + "\"";
            return false;
        }
        if (!c.loader.empty() && c.loader != l) {
            *err = "conflicting loaders \"" + c.loader + "\" and \"" + l + "\"";
            return false;
        }
        c.loader = l;
    }

    if (o.contains("version")) {
        if (!o["version"].is_string() || o["version"].get<std::string>().empty()) {
            *err = "\"version\" must be a non-empty version range string";
            return false;
        }
        c.version_raw = o["version"].get<std::string>();
        std::string rerr;
        if (!kiln::semver::Range::parse(c.version_raw, &c.range, &rerr)) {
            *err = "invalid version range \"" + c.version_raw + "\": " + rerr;
            return false;
        }
        c.has_range = true;
    }

    bool has_installed_field = false;
    if (o.contains("installed")) {
        if (!o["installed"].is_boolean()) {
            *err = "\"installed\" must be true or false";
            return false;
        }
        has_installed_field = true;
        c.installed_only = o["installed"].get<bool>();
    }

    if (o.contains("side")) {
        if (!o["side"].is_string()) {
            *err = "\"side\" must be \"client\" or \"server\"";
            return false;
        }
        c.side = lower_ascii(o["side"].get<std::string>());
        if (c.side != "client" && c.side != "server") {
            *err = "\"side\" must be \"client\" or \"server\"";
            return false;
        }
    }

    if (c.mod_id.empty() && c.side.empty()) {
        *err = "condition must specify a mod (\"mod\", \"shroudforgeMod\", ...) or \"side\"";
        return false;
    }
    if (c.mod_id.empty() && (!c.loader.empty() || c.has_range || has_installed_field)) {
        *err = "\"loader\", \"version\", and \"installed\" require a mod id";
        return false;
    }
    *out = std::move(c);
    return true;
}

inline bool eval_clause(const Clause& c, const std::vector<ModRecord>& mods, bool is_server, std::string* detail_out) {
    if (!c.side.empty()) {
        const bool want_server = (c.side == "server");
        if (want_server != is_server) {
            *detail_out = std::string("side is ") + (is_server ? "server" : "client") + ", expected " + c.side;
            return false;
        }
    }
    if (c.mod_id.empty()) {
        *detail_out = "side=" + c.side;
        return true;
    }

    auto version_matches = [&](const ModRecord& m) -> bool {
        if (!c.has_range || c.range.any()) return true;
        kiln::semver::Version v;
        return !m.version.empty() && kiln::semver::parse(m.version, &v) && c.range.satisfies(v);
    };

    const ModRecord* best_installed = nullptr;
    const ModRecord* best_installed_match = nullptr;
    const ModRecord* best_enabled = nullptr;
    const ModRecord* best_enabled_match = nullptr;
    for (const auto& m : mods) {
        if (!c.loader.empty() && !iequals(m.loader, c.loader)) continue;
        if (!matches_mod_id(m, c.mod_id)) continue;
        const bool vm = version_matches(m);
        if (m.installed) {
            if (!best_installed) best_installed = &m;
            if (vm && !best_installed_match) best_installed_match = &m;
        }
        if (m.installed && m.enabled) {
            if (!best_enabled) best_enabled = &m;
            if (vm && !best_enabled_match) {
                best_enabled_match = &m;
                break;
            }
        }
    }

    const std::string target = (c.loader.empty() ? std::string{} : (c.loader + ":")) + c.mod_id;
    const ModRecord* chosen = c.installed_only
        ? (best_enabled_match ? best_enabled_match
           : best_installed_match ? best_installed_match
           : best_enabled ? best_enabled
           : best_installed)
        : (best_enabled_match ? best_enabled_match : best_enabled);
    if (!chosen) {
        if (!c.installed_only && best_installed) {
            *detail_out = target + " is installed (" + (best_installed->version.empty() ? "no version" : best_installed->version) +
                          ") but not enabled";
        } else {
            *detail_out = target + " is not " + (c.installed_only ? "installed" : "enabled");
        }
        return false;
    }
    if (c.has_range && !c.range.any()) {
        kiln::semver::Version v;
        if (chosen->version.empty() || !kiln::semver::parse(chosen->version, &v)) {
            *detail_out = target + " has version \"" + chosen->version + "\", which does not match " + c.version_raw;
            return false;
        }
        if (!c.range.satisfies(v)) {
            *detail_out = target + " is version " + chosen->version + ", does not match " + c.version_raw;
            return false;
        }
    }
    *detail_out = chosen->loader + ":" + chosen->id +
                  (chosen->version.empty() ? "" : (" " + chosen->version)) +
                  (chosen->enabled ? " is enabled" : " is installed");
    return true;
}

inline bool parse_list(const nlohmann::json& j, const char* key, std::vector<Clause>* out, std::string* err) {
    if (!j.contains(key)) return true;
    const auto& v = j[key];
    if (v.is_object()) {
        Clause c;
        if (!parse_clause(v, &c, err)) {
            *err = std::string(key) + ": " + *err;
            return false;
        }
        out->push_back(std::move(c));
        return true;
    }
    if (v.is_array()) {
        for (size_t i = 0; i < v.size(); ++i) {
            Clause c;
            if (!parse_clause(v[i], &c, err)) {
                *err = std::string(key) + "[" + std::to_string(i) + "]: " + *err;
                return false;
            }
            out->push_back(std::move(c));
        }
        return true;
    }
    *err = std::string("\"") + key + "\" must be a condition object or an array of condition objects";
    return false;
}

}  // namespace detail

// Parses kiln.profile's known_mods() JSON array into ModRecords.
inline std::vector<ModRecord> parse_known_mods(std::string_view json_text) {
    std::vector<ModRecord> out;
    if (json_text.empty()) return out;
    try {
        const auto arr = nlohmann::json::parse(json_text);
        if (!arr.is_array()) return out;
        for (const auto& o : arr) {
            if (!o.is_object()) continue;
            if (!o.contains("id") || !o["id"].is_string()) continue;
            ModRecord m;
            m.id = o["id"].get<std::string>();
            if (m.id.empty()) continue;
            if (o.contains("loader") && o["loader"].is_string()) m.loader = detail::lower_ascii(o["loader"].get<std::string>());
            if (o.contains("version") && o["version"].is_string()) m.version = o["version"].get<std::string>();
            m.installed = !o.contains("installed") || !o["installed"].is_boolean() || o["installed"].get<bool>();
            m.enabled = o.contains("enabled") && o["enabled"].is_boolean() && o["enabled"].get<bool>();
            if (o.contains("aliases") && o["aliases"].is_array())
                for (const auto& a : o["aliases"])
                    if (a.is_string() && !a.get<std::string>().empty()) m.aliases.push_back(a.get<std::string>());
            out.push_back(std::move(m));
        }
    } catch (...) {
    }
    return out;
}

// Evaluates top-level "when" and "unless" on a skills/*.json document.
inline Result evaluate(const nlohmann::json& doc, const std::vector<ModRecord>& mods, bool is_server) {
    Result res;
    if (!doc.is_object()) return res;
    std::vector<detail::Clause> when_clauses, unless_clauses;
    std::string err;
    if (!detail::parse_list(doc, "when", &when_clauses, &err) ||
        !detail::parse_list(doc, "unless", &unless_clauses, &err)) {
        res.valid = false;
        res.matched = false;
        res.had_conditions = true;
        res.summary = err;
        return res;
    }
    res.had_conditions = !when_clauses.empty() || !unless_clauses.empty();
    if (!res.had_conditions) return res;

    std::string met_parts;
    for (const auto& c : when_clauses) {
        std::string info;
        if (!detail::eval_clause(c, mods, is_server, &info)) {
            res.matched = false;
            res.summary = "when not met: " + info;
            return res;
        }
        if (!met_parts.empty()) met_parts += "; ";
        met_parts += info;
    }
    for (const auto& c : unless_clauses) {
        std::string info;
        if (detail::eval_clause(c, mods, is_server, &info)) {
            res.matched = false;
            res.summary = "unless matched: " + info;
            return res;
        }
        if (!met_parts.empty()) met_parts += "; ";
        met_parts += "not (" + detail::describe_clause(c) + ")";
    }
    res.matched = true;
    res.summary = met_parts;
    return res;
}

}  // namespace kiln::skills::conditions
