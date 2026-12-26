// SPDX-License-Identifier: MIT
// Cross-loader mod inventory (1.0, kiln#389): discovers every mod Kiln knows across every loader
// (kiln, native, plugin, emf, eml, shroudforge, set, greeneye, flame, shroudtopia, enshwick,
// shroudlink, ember, dllmod), reporting whether each is installed, whether it is on for this
// process, and its version.
//
// Portable header-only C++20 (no Windows calls): host-tested by native/core/tests/mod_inventory_test.cpp
// and called by kiln.profile's known_mods() in native/core/src/services/profile.cpp.
#pragma once
#include <algorithm>
#include <cctype>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <optional>
#include <set>
#include <string>
#include <string_view>
#include <unordered_set>
#include <vector>

#include "nlohmann/json.hpp"
#include "services/kiln_launch.h"
#include "services/kiln_profile.h"

namespace kiln::mod_inventory {

struct KnownMod {
    std::string id;
    std::string loader;   // canonical lowercase loader name: kiln, native, plugin, emf, eml, shroudforge, ...
    std::string name;     // display name (never empty in serialized output; falls back to id)
    std::string version;  // empty when not declared
    std::string path;     // resolved filesystem path (internal; not serialized in public JSON)
    bool installed = true;
    bool enabled = false;
    std::vector<std::string> aliases;  // alternate ids (e.g. profile id != mod.json id)
};

struct ProfileEntry {
    std::string loader;
    std::string id;
    std::string version;
    std::string path;
    bool enabled = true;
};

struct Inputs {
    uint32_t profile_mode = KILN_PROFILE_LEGACY;
    uint32_t profile_dropins = 0xFu;  // bitmask for kiln, native, plugin, emf
    std::string_view profile_json;    // raw profile.json text (ACTIVE / ONCE)
    std::vector<ProfileEntry> profile_entries;
    uint32_t side = KILN_SIDE_SERVER;
    uint32_t launch_backend = KILN_LAUNCH_BACKEND_NONE;
    bool hosted_server_mods = true;   // kiln.json mods.hosted (client hosting server-only Kiln mods)
    std::filesystem::path game_dir;
    std::filesystem::path kiln_dir;
    std::filesystem::path state_dir;
    uint32_t current_pid = 0;         // 0 = skip PID filter on state files (host tests)
};

namespace detail {

namespace fs = std::filesystem;
using nlohmann::json;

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

inline fs::path u8path(std::string_view s) {
    std::u8string u(s.size(), u8'\0');
    for (size_t i = 0; i < s.size(); ++i) u[i] = static_cast<char8_t>(static_cast<unsigned char>(s[i]));
    return fs::path(u);
}

inline std::string utf8(const fs::path& p) {
    const auto u = p.u8string();
    std::string s(u.size(), '\0');
    for (size_t i = 0; i < u.size(); ++i) s[i] = static_cast<char>(u[i]);
    return s;
}

inline std::string norm_path_key(const fs::path& p) {
    std::error_code ec;
    const fs::path c = fs::weakly_canonical(p, ec);
    std::string s = utf8(ec ? p.lexically_normal() : c);
    std::replace(s.begin(), s.end(), '\\', '/');
    while (s.size() > 1 && s.back() == '/') s.pop_back();
    return lower_ascii(s);
}

inline std::string folder_name(const fs::path& p) {
    return utf8(p.filename());
}

inline std::optional<json> read_json(const fs::path& file) {
    std::error_code ec;
    if (!fs::is_regular_file(file, ec)) return std::nullopt;
    const auto sz = fs::file_size(file, ec);
    if (ec || sz > (1u << 20)) return std::nullopt;
    std::ifstream in(file, std::ios::binary);
    if (!in) return std::nullopt;
    std::string text;
    text.resize(static_cast<size_t>(sz));
    if (sz > 0 && !in.read(text.data(), static_cast<std::streamsize>(sz))) return std::nullopt;
    if (text.size() >= 3 && static_cast<unsigned char>(text[0]) == 0xEF &&
        static_cast<unsigned char>(text[1]) == 0xBB && static_cast<unsigned char>(text[2]) == 0xBF)
        text.erase(0, 3);
    try {
        return json::parse(text, nullptr, true, true);
    } catch (...) {
        return std::nullopt;
    }
}

inline std::string jstr(const json& o, const char* key) {
    if (!o.is_object()) return {};
    const auto it = o.find(key);
    return it != o.end() && it->is_string() ? it->get<std::string>() : std::string{};
}

// Conservative top-level key = "value" reader for Enshwick pack.toml (id, name, version, side).
inline void read_pack_toml(const fs::path& file, std::string& id, std::string& name, std::string& version, std::string& side) {
    std::error_code ec;
    if (!fs::is_regular_file(file, ec) || fs::file_size(file, ec) > (256u << 10)) return;
    std::ifstream in(file, std::ios::binary);
    std::string line;
    bool in_table = false;
    while (std::getline(in, line)) {
        size_t i = 0;
        while (i < line.size() && (line[i] == ' ' || line[i] == '\t' || line[i] == '\r')) ++i;
        if (i >= line.size() || line[i] == '#') continue;
        if (line[i] == '[') { in_table = true; continue; }
        if (in_table) continue;
        const size_t eq = line.find('=', i);
        if (eq == std::string::npos) continue;
        size_t ke = eq;
        while (ke > i && (line[ke - 1] == ' ' || line[ke - 1] == '\t')) --ke;
        const std::string key = line.substr(i, ke - i);
        size_t vs = eq + 1;
        while (vs < line.size() && (line[vs] == ' ' || line[vs] == '\t')) ++vs;
        if (vs >= line.size() || (line[vs] != '"' && line[vs] != '\'')) continue;
        const char q = line[vs++];
        std::string val;
        while (vs < line.size() && line[vs] != q) {
            if (q == '"' && line[vs] == '\\' && vs + 1 < line.size()) {
                ++vs;
                val.push_back(line[vs++]);
            } else {
                val.push_back(line[vs++]);
            }
        }
        if (vs >= line.size() || line[vs] != q) continue;
        if (key == "id" && id.empty()) id = val;
        else if (key == "name" && name.empty()) name = val;
        else if (key == "version" && version.empty()) version = val;
        else if (key == "side" && side.empty()) side = val;
    }
}

inline bool has_dll(const fs::path& dir) {
    std::error_code ec;
    for (auto it = fs::directory_iterator(dir, ec); !ec && it != fs::directory_iterator(); it.increment(ec)) {
        if (!it->is_regular_file(ec)) continue;
        const std::string ext = lower_ascii(utf8(it->path().extension()));
        if (ext == ".dll") return true;
    }
    return false;
}

// Same rule as ksf::own_skip_detail::runs (native/plugins/shroudforge/src/own_skip.h).
inline bool shroudforge_runs(const fs::path& dir, bool is_server) {
    std::error_code ec;
    if (!fs::exists(dir / "mod.json", ec)) return true;
    const auto j = read_json(dir / "extended.mod.json");
    if (!j || !j->is_object()) return false;
    const auto enabled = j->find("enabled");
    if (enabled == j->end() || !enabled->is_boolean() || !enabled->get<bool>()) return false;
    const std::string launcher = jstr(*j, "launcher");
    const bool eml = launcher == "EML";
    const auto targets = j->find("targets");
    if (targets == j->end() || !targets->is_array()) return !is_server || eml;
    bool client = false, on_server = false;
    for (const auto& t : *targets) {
        if (!t.is_string()) continue;
        client |= t.get<std::string>() == "client";
        on_server |= t.get<std::string>() == "server";
    }
    return is_server ? on_server : (client || !on_server);
}

inline bool shroudforge_targets_side(const fs::path& dir, bool is_server) {
    const auto j = read_json(dir / "extended.mod.json");
    if (!j || !j->is_object()) return true;
    const auto targets = j->find("targets");
    if (targets == j->end() || !targets->is_array()) return !is_server;
    bool client = false, on_server = false;
    for (const auto& t : *targets) {
        if (!t.is_string()) continue;
        client |= t.get<std::string>() == "client";
        on_server |= t.get<std::string>() == "server";
    }
    return is_server ? on_server : (client || !on_server);
}

inline bool is_sf_eml_launcher(const fs::path& dir) {
    const auto j = read_json(dir / "extended.mod.json");
    return j && j->is_object() && jstr(*j, "launcher") == "EML";
}

// Matches NetAdvertise.ShroudForgeRoot / kiln-manage shroudforge::mods_dir.
inline fs::path shroudforge_root(const fs::path& game_dir) {
    const auto cfg = read_json(game_dir / "shroudforge" / "config" / "modloader-config.json");
    if (cfg && cfg->is_object() && cfg->contains("paths") && (*cfg)["paths"].is_object()) {
        std::string configured = jstr((*cfg)["paths"], "mods");
        if (!configured.empty()) {
#ifndef _WIN32
            if (configured.size() >= 2 && (configured[0] == 'Z' || configured[0] == 'z') && configured[1] == ':') {
                std::string unix_p = configured.substr(2);
                std::replace(unix_p.begin(), unix_p.end(), '\\', '/');
                return u8path(unix_p);
            }
#endif
            std::replace(configured.begin(), configured.end(), '\\', '/');
            fs::path p = u8path(configured);
            return p.is_absolute() ? p : (game_dir / p);
        }
    }
    return game_dir / "mods";
}

// Folders listed in kiln/.install.json (runtime parts' Kiln mods, e.g. kiln-admin).
inline std::unordered_set<std::string> runtime_receipt_folders(const fs::path& kiln_dir) {
    std::unordered_set<std::string> out;
    const auto j = read_json(kiln_dir / ".install.json");
    if (!j || !j->is_object() || !j->contains("files") || !(*j)["files"].is_array()) return out;
    for (const auto& f : (*j)["files"]) {
        if (!f.is_object()) continue;
        std::string p = jstr(f, "path");
        std::replace(p.begin(), p.end(), '\\', '/');
        // kiln/mods/<folder>/kiln.mod.json
        const std::string low = lower_ascii(p);
        if (!low.starts_with("kiln/mods/") || !low.ends_with("/kiln.mod.json")) continue;
        const size_t start = 10;
        const size_t end = p.size() - 14;
        if (end > start && p.find('/', start) == end) out.insert(lower_ascii(p.substr(start, end - start)));
    }
    return out;
}

struct SfState {
    bool has_state = false;
    bool runtime_off = false;                             // mode is "off", "not-installed", or "failed"
    std::unordered_set<std::string> skipped_keys;         // lower folder name, id, or package skipped by kiln-shroudforge
    std::unordered_set<std::string> running_off_keys;     // lower folder name, id, or package off in profile but still running
};

inline bool sf_state_matches(const std::unordered_set<std::string>& set, const std::string& id,
                             const std::string& folder, const std::vector<std::string>& aliases) {
    if (!folder.empty() && set.count(lower_ascii(folder)) != 0) return true;
    if (!id.empty() && set.count(lower_ascii(id)) != 0) return true;
    for (const auto& a : aliases)
        if (!a.empty() && set.count(lower_ascii(a)) != 0) return true;
    return false;
}

inline SfState read_sf_state(const fs::path& state_dir, uint32_t current_pid) {
    SfState st;
    if (state_dir.empty()) return st;
    const auto j = read_json(state_dir / "shroudforge.json");
    if (!j || !j->is_object()) return st;
    if (current_pid != 0) {
        if (!j->contains("pid") || !(*j)["pid"].is_number_integer() || (*j)["pid"].get<uint64_t>() != current_pid)
            return st;
    }
    st.has_state = true;
    const std::string mode = lower_ascii(jstr(*j, "mode"));
    if (mode == "off" || mode == "not-installed" || mode == "failed") st.runtime_off = true;
    if (!j->contains("profileOff") || !(*j)["profileOff"].is_array()) return st;
    for (const auto& row : (*j)["profileOff"]) {
        if (!row.is_object()) continue;
        std::string p = jstr(row, "path");
        while (!p.empty() && (p.back() == '\\' || p.back() == '/')) p.pop_back();
        const size_t slash = p.find_last_of("\\/");
        const std::string fname = lower_ascii(slash == std::string::npos ? p : p.substr(slash + 1));
        const std::string id = lower_ascii(jstr(row, "id"));
        const std::string pkg = lower_ascii(jstr(row, "package"));
        const bool skipped = row.contains("skipped") && row["skipped"].is_boolean() && row["skipped"].get<bool>();
        auto& dst = skipped ? st.skipped_keys : st.running_off_keys;
        if (!fname.empty()) dst.insert(fname);
        if (!id.empty()) dst.insert(id);
        if (!pkg.empty()) dst.insert(pkg);
    }
    return st;
}

// Reads kiln/state/sfi.json (format 1, crates/sfi/kiln-sfi/src/state/reducer.rs):
// launch.pid identifies this process; phase "aside" or "refused" means kiln-sfi ran no packages;
// packages[] rows carry {id, intent, data, lua, runtimeActive, archivePresent, skip}.
inline std::unordered_set<std::string> read_sfi_active(const fs::path& state_dir, uint32_t current_pid,
                                                       bool& has_sfi, bool& sfi_off) {
    has_sfi = false;
    sfi_off = false;
    std::unordered_set<std::string> out;
    if (state_dir.empty()) return out;
    const auto j = read_json(state_dir / "sfi.json");
    if (!j || !j->is_object()) return out;
    if (current_pid != 0) {
        uint64_t file_pid = 0;
        bool found_pid = false;
        if (j->contains("launch") && (*j)["launch"].is_object() &&
            (*j)["launch"].contains("pid") && (*j)["launch"]["pid"].is_number_integer()) {
            file_pid = (*j)["launch"]["pid"].get<uint64_t>();
            found_pid = true;
        } else if (j->contains("pid") && (*j)["pid"].is_number_integer()) {
            file_pid = (*j)["pid"].get<uint64_t>();
            found_pid = true;
        }
        if (!found_pid || file_pid != current_pid) return out;
    }
    const std::string phase = lower_ascii(jstr(*j, "phase"));
    if (phase == "aside" || phase == "refused") {
        has_sfi = true;
        sfi_off = true;
        return out;
    }
    if (!j->contains("packages") || !(*j)["packages"].is_array()) return out;
    has_sfi = true;
    for (const auto& p : (*j)["packages"]) {
        if (p.is_string()) {
            out.insert(lower_ascii(p.get<std::string>()));
        } else if (p.is_object()) {
            const std::string intent = lower_ascii(jstr(p, "intent"));
            if (!intent.empty() && intent != "selected") continue;
            const std::string data = lower_ascii(jstr(p, "data"));
            const std::string lua = lower_ascii(jstr(p, "lua"));
            const bool runtime_active = p.contains("runtimeActive") && p["runtimeActive"].is_boolean() && p["runtimeActive"].get<bool>();
            const bool archive_present = p.contains("archivePresent") && p["archivePresent"].is_boolean() && p["archivePresent"].get<bool>();
            const bool has_skip = p.contains("skip") && !p["skip"].is_null();
            if (has_skip && !runtime_active && !archive_present && data != "applied" && lua != "running") continue;
            if (data == "excluded" && !runtime_active && lua != "running") continue;
            // Compatibility with minimal status-only fixtures: reject non-active status strings if present.
            const std::string status = lower_ascii(jstr(p, "status"));
            if (!status.empty() && status != "ok" && status != "active" && status != "loaded" && status != "applied")
                continue;
            const std::string id = jstr(p, "id");
            if (!id.empty()) out.insert(lower_ascii(id));
            const std::string pkg = jstr(p, "package");
            if (!pkg.empty()) out.insert(lower_ascii(pkg));
        }
    }
    return out;
}

inline std::unordered_set<std::string> parse_dropin_loaders(uint32_t profile_mode, uint32_t profile_dropins, std::string_view profile_json) {
    std::unordered_set<std::string> allowed;
    static constexpr const char* kAllLoaders[] = {
        "kiln", "native", "plugin", "emf", "eml", "shroudforge", "set",
        "greeneye", "flame", "shroudtopia", "enshwick", "shroudlink", "ember", "dllmod",
    };
    if (profile_mode == KILN_PROFILE_LEGACY) {
        for (const char* l : kAllLoaders) allowed.insert(l);
        return allowed;
    }
    if (profile_mode == KILN_PROFILE_NO_MODS || profile_mode == KILN_PROFILE_INVALID) return allowed;
    static constexpr const char* kCoreKinds[4] = {"kiln", "native", "plugin", "emf"};
    for (uint32_t i = 0; i < 4; ++i)
        if (profile_dropins & (1u << i)) allowed.insert(kCoreKinds[i]);
    if (!profile_json.empty()) {
        try {
            const json doc = json::parse(profile_json, nullptr, true, true);
            if (doc.is_object() && doc.contains("dropins")) {
                const json& d = doc["dropins"];
                if (d.is_boolean() && d.get<bool>()) {
                    for (const char* l : kAllLoaders) allowed.insert(l);
                } else if (d.is_array()) {
                    for (const auto& k : d)
                        if (k.is_string()) allowed.insert(lower_ascii(k.get<std::string>()));
                }
            }
        } catch (...) {
        }
    }
    return allowed;
}

inline void add_alias(KnownMod& m, const std::string& alias) {
    if (alias.empty() || iequals(alias, m.id)) return;
    for (const auto& a : m.aliases)
        if (iequals(a, alias)) return;
    m.aliases.push_back(alias);
}

inline bool mod_matches_id(const KnownMod& m, std::string_view id) {
    if (iequals(m.id, id)) return true;
    for (const auto& a : m.aliases)
        if (iequals(a, id)) return true;
    return false;
}

inline bool side_allows_kiln(const std::string& side, bool is_server, bool hosted_server_mods) {
    const std::string s = lower_ascii(side);
    if (s == "client") return !is_server;
    if (s == "server" || s.empty()) return is_server || hosted_server_mods;
    return true;  // "both"
}

inline bool side_allows_native(const std::string& side, bool is_server) {
    const std::string s = lower_ascii(side);
    if (s == "client") return !is_server;
    if (s == "server") return is_server;
    return true;
}

inline void enrich_from_folder(const std::string& loader, const fs::path& path, KnownMod& m, std::string& out_side) {
    std::error_code ec;
    if (!fs::is_directory(path, ec)) return;
    if (loader == "kiln") {
        if (const auto j = read_json(path / "kiln.mod.json"); j && j->is_object()) {
            const std::string jid = jstr(*j, "id");
            if (m.id.empty()) m.id = jid;
            else add_alias(m, jid);
            if (m.name.empty()) m.name = jstr(*j, "name");
            if (m.version.empty()) m.version = jstr(*j, "version");
            out_side = jstr(*j, "side");
        }
    } else if (loader == "native") {
        if (const auto j = read_json(path / "native.json"); j && j->is_object()) {
            const std::string jid = jstr(*j, "id");
            if (m.id.empty()) m.id = jid;
            else add_alias(m, jid);
            if (m.name.empty()) m.name = jstr(*j, "name");
            if (m.version.empty()) m.version = jstr(*j, "version");
            out_side = jstr(*j, "side");
        }
    } else if (loader == "flame") {
        if (const auto j = read_json(path / "flame.json"); j && j->is_object()) {
            const std::string jid = jstr(*j, "id");
            if (m.id.empty()) m.id = jid;
            else add_alias(m, jid);
            if (m.name.empty()) m.name = jstr(*j, "name");
            if (m.version.empty()) m.version = jstr(*j, "version");
        }
    } else if (loader == "enshwick") {
        std::string tid, tname, tver, tside;
        read_pack_toml(path / "pack.toml", tid, tname, tver, tside);
        if (m.id.empty()) m.id = tid;
        else add_alias(m, tid);
        if (m.name.empty()) m.name = tname;
        if (m.version.empty()) m.version = tver;
        out_side = tside;
    } else {
        if (const auto j = read_json(path / "mod.json"); j && j->is_object()) {
            const std::string jid = jstr(*j, "id");
            if (m.id.empty()) m.id = jid;
            else add_alias(m, jid);
            if (m.name.empty()) m.name = jstr(*j, "name");
            if (m.version.empty()) m.version = jstr(*j, "version");
        }
    }
    if (m.id.empty()) m.id = folder_name(path);
    if (m.name.empty()) m.name = m.id;
}

}  // namespace detail

inline std::vector<KnownMod> collect(const Inputs& in) {
    using namespace detail;
    namespace fs = std::filesystem;

    std::vector<KnownMod> out;
    const bool is_server = in.side == KILN_SIDE_SERVER;
    const bool global_off = in.profile_mode == KILN_PROFILE_NO_MODS || in.profile_mode == KILN_PROFILE_INVALID;
    const bool has_profile = in.profile_mode == KILN_PROFILE_ACTIVE || in.profile_mode == KILN_PROFILE_ONCE;
    const auto dropin_loaders = parse_dropin_loaders(in.profile_mode, in.profile_dropins, in.profile_json);
    const SfState sf_state = read_sf_state(in.state_dir, in.current_pid);
    bool has_sfi = false, sfi_off = false;
    const auto sfi_active = in.launch_backend == KILN_LAUNCH_BACKEND_KILN
        ? read_sfi_active(in.state_dir, in.current_pid, has_sfi, sfi_off)
        : std::unordered_set<std::string>{};
    const fs::path sf_root = in.game_dir.empty() ? fs::path{} : shroudforge_root(in.game_dir);

    std::unordered_set<std::string> seen_paths;  // "<loader>|<normpath>"
    std::unordered_set<std::string> profile_ids; // "<loader>|<lowerid>"

    auto find_existing = [&](const std::string& loader, const std::string& id, const std::string& norm_p) -> KnownMod* {
        for (auto& m : out) {
            if (m.loader != loader) continue;
            if (!norm_p.empty() && !m.path.empty() && norm_path_key(u8path(m.path)) == norm_p) return &m;
            if (!id.empty() && mod_matches_id(m, id)) return &m;
        }
        return nullptr;
    };

    // 1. Active / play-once profile entries.
    std::error_code ec;
    if (has_profile) {
        for (const auto& pe : in.profile_entries) {
            const std::string loader = lower_ascii(pe.loader);
            const fs::path p = pe.path.empty() ? fs::path{} : u8path(pe.path);
            const bool present = !p.empty() && (fs::is_directory(p, ec) || fs::is_regular_file(p, ec));
            if (!present) continue;

            KnownMod m;
            m.loader = loader;
            m.id = pe.id;
            m.version = pe.version;
            m.path = utf8(p);
            m.installed = true;

            std::string side;
            enrich_from_folder(loader, p, m, side);
            if (loader == "plugin" && m.id.empty()) m.id = utf8(p.stem());
            if (m.name.empty()) m.name = m.id;
            const std::string fname = lower_ascii(folder_name(p));
            add_alias(m, folder_name(p));

            bool en = !global_off && pe.enabled;
            if (en && loader == "kiln") en = side_allows_kiln(side, is_server, in.hosted_server_mods);
            else if (en && loader == "native") en = side_allows_native(side, is_server);
            else if (en && loader == "enshwick" && lower_ascii(side) == "server" && !is_server) en = false;
            else if (loader == "shroudforge") {
                if (in.launch_backend == KILN_LAUNCH_BACKEND_KILN) {
                    if (has_sfi) {
                        en = !global_off && !sfi_off &&
                             (sfi_active.count(lower_ascii(m.id)) != 0 ||
                              std::any_of(m.aliases.begin(), m.aliases.end(), [&](const std::string& a) {
                                  return sfi_active.count(lower_ascii(a)) != 0;
                              }));
                    } else {
                        en = !global_off && pe.enabled && shroudforge_targets_side(p, is_server);
                    }
                } else {
                    if (sf_state.runtime_off) en = false;
                    else if (sf_state_matches(sf_state.skipped_keys, m.id, fname, m.aliases)) en = false;
                    else if (!pe.enabled && sf_state_matches(sf_state.running_off_keys, m.id, fname, m.aliases)) en = !global_off;
                    else if (en) {
                        // In copy mode pe.path may point into the launcher library while ShroudForge reads <sf_root>/<folder>.
                        const fs::path live = !sf_root.empty() && fs::exists(sf_root / p.filename() / "extended.mod.json", ec)
                            ? (sf_root / p.filename())
                            : p;
                        if (fs::exists(live / "extended.mod.json", ec)) en = shroudforge_runs(live, is_server);
                    }
                }
            }
            m.enabled = en;

            const std::string np = norm_path_key(p);
            seen_paths.insert(loader + "|" + np);
            profile_ids.insert(loader + "|" + lower_ascii(m.id));
            for (const auto& a : m.aliases) profile_ids.insert(loader + "|" + lower_ascii(a));
            out.push_back(std::move(m));
        }
    }

    auto list_subdirs = [](const fs::path& root) {
        std::vector<fs::path> dirs;
        std::error_code lec;
        if (root.empty() || !fs::is_directory(root, lec)) return dirs;
        for (auto it = fs::directory_iterator(root, lec); !lec && it != fs::directory_iterator(); it.increment(lec)) {
            const std::string fn = folder_name(it->path());
            if (fn.empty() || fn[0] == '.') continue;
            if (it->is_symlink(lec) || !it->is_directory(lec)) continue;
            dirs.push_back(it->path());
        }
        std::sort(dirs.begin(), dirs.end());
        return dirs;
    };

    auto add_or_update = [&](KnownMod m) {
        const std::string np = m.path.empty() ? std::string{} : norm_path_key(u8path(m.path));
        if (!np.empty() && seen_paths.count(m.loader + "|" + np) != 0) return;
        if (KnownMod* existing = find_existing(m.loader, m.id, np)) {
            // For ShroudForge in non-kiln-backend starts, only flip a profile-off library entry to enabled when
            // shroudforge.json explicitly reports that the player's own folder still runs (could not be skipped).
            if (m.loader == "shroudforge" && m.enabled && !existing->enabled && in.launch_backend != KILN_LAUNCH_BACKEND_KILN &&
                sf_state_matches(sf_state.running_off_keys, m.id, folder_name(u8path(m.path)), m.aliases)) {
                existing->enabled = true;
                if (existing->version.empty()) existing->version = m.version;
            }
            for (const auto& a : m.aliases) add_alias(*existing, a);
            return;
        }
        if (m.name.empty()) m.name = m.id;
        if (!np.empty()) seen_paths.insert(m.loader + "|" + np);
        out.push_back(std::move(m));
    };

    // 2. Kiln drop-ins (<kiln>/mods/* and *.kiln).
    if (!in.kiln_dir.empty()) {
        const fs::path mods_dir = in.kiln_dir / "mods";
        const bool allow_kiln_dropin = dropin_loaders.count("kiln") != 0;
        const auto receipt = allow_kiln_dropin ? std::unordered_set<std::string>{} : runtime_receipt_folders(in.kiln_dir);
        for (const auto& dir : list_subdirs(mods_dir)) {
            if (!fs::exists(dir / "kiln.mod.json", ec)) continue;
            const std::string fn = lower_ascii(folder_name(dir));
            const bool is_runtime_own = !allow_kiln_dropin && receipt.count(fn) != 0;
            KnownMod m;
            m.loader = "kiln";
            m.path = utf8(dir);
            m.installed = true;
            std::string side;
            enrich_from_folder("kiln", dir, m, side);
            const bool profile_listed = profile_ids.count("kiln|" + lower_ascii(m.id)) != 0;
            if (profile_listed) continue;  // profile wins over drop-in
            const bool disabled_file = fs::exists(dir / ".disabled", ec);
            m.enabled = !global_off && (allow_kiln_dropin || is_runtime_own) && !disabled_file &&
                        side_allows_kiln(side, is_server, in.hosted_server_mods);
            add_or_update(std::move(m));
        }
        // .kiln archive packages in kiln/mods
        if (fs::is_directory(mods_dir, ec)) {
            std::vector<fs::path> pkgs;
            for (auto it = fs::directory_iterator(mods_dir, ec); !ec && it != fs::directory_iterator(); it.increment(ec)) {
                if (!it->is_regular_file(ec)) continue;
                if (lower_ascii(utf8(it->path().extension())) == ".kiln") pkgs.push_back(it->path());
            }
            std::sort(pkgs.begin(), pkgs.end());
            for (const auto& pkg : pkgs) {
                KnownMod m;
                m.loader = "kiln";
                m.id = utf8(pkg.stem());
                m.name = m.id;
                m.path = utf8(pkg);
                m.installed = true;
                if (profile_ids.count("kiln|" + lower_ascii(m.id)) != 0) continue;
                m.enabled = !global_off && allow_kiln_dropin;
                add_or_update(std::move(m));
            }
        }

        // Native mods (<kiln>/native/*)
        const bool allow_native = dropin_loaders.count("native") != 0;
        for (const auto& dir : list_subdirs(in.kiln_dir / "native")) {
            if (!fs::exists(dir / "native.json", ec)) continue;
            KnownMod m;
            m.loader = "native";
            m.path = utf8(dir);
            m.installed = true;
            std::string side;
            enrich_from_folder("native", dir, m, side);
            if (profile_ids.count("native|" + lower_ascii(m.id)) != 0) continue;
            m.enabled = !global_off && allow_native && !fs::exists(dir / ".disabled", ec) && side_allows_native(side, is_server);
            add_or_update(std::move(m));
        }

        // Third-party plugin DLLs (<kiln>/plugins/*.dll, skipping Kiln's own kiln-*.dll)
        const bool allow_plugin = dropin_loaders.count("plugin") != 0;
        const fs::path plugins_dir = in.kiln_dir / "plugins";
        if (fs::is_directory(plugins_dir, ec)) {
            std::vector<fs::path> dlls;
            for (auto it = fs::directory_iterator(plugins_dir, ec); !ec && it != fs::directory_iterator(); it.increment(ec)) {
                if (!it->is_regular_file(ec)) continue;
                if (lower_ascii(utf8(it->path().extension())) != ".dll") continue;
                const std::string stem = lower_ascii(utf8(it->path().stem()));
                if (stem.starts_with("kiln-")) continue;
                dlls.push_back(it->path());
            }
            std::sort(dlls.begin(), dlls.end());
            for (const auto& dll : dlls) {
                KnownMod m;
                m.loader = "plugin";
                m.id = utf8(dll.stem());
                m.name = m.id;
                m.path = utf8(dll);
                m.installed = true;
                if (profile_ids.count("plugin|" + lower_ascii(m.id)) != 0) continue;
                m.enabled = !global_off && allow_plugin;
                add_or_update(std::move(m));
            }
        }
    }

    // 3. Other engines' drop-in folders under <game>.
    if (!in.game_dir.empty()) {
        // EMF (<game>/emf/mods/*)
        const bool allow_emf = dropin_loaders.count("emf") != 0;
        for (const auto& dir : list_subdirs(in.game_dir / "emf" / "mods")) {
            if (!fs::exists(dir / "mod.json", ec)) continue;
            KnownMod m;
            m.loader = "emf";
            m.path = utf8(dir);
            m.installed = true;
            std::string side;
            enrich_from_folder("emf", dir, m, side);
            if (profile_ids.count("emf|" + lower_ascii(m.id)) != 0) continue;
            m.enabled = !global_off && allow_emf && !fs::exists(dir / ".disabled", ec);
            add_or_update(std::move(m));
        }

        // EML (<game>/kiln/eml/mods/* and <game>/mods/* with mod.json + src/mod.lua or launcher=="EML")
        const bool allow_eml = dropin_loaders.count("eml") != 0;
        auto scan_eml_dir = [&](const fs::path& dir) {
            KnownMod m;
            m.loader = "eml";
            m.path = utf8(dir);
            m.installed = true;
            std::string side;
            enrich_from_folder("eml", dir, m, side);
            add_alias(m, folder_name(dir));
            if (profile_ids.count("eml|" + lower_ascii(m.id)) != 0) return;
            bool en = !global_off && allow_eml && !fs::exists(dir / ".disabled", ec);
            if (en && fs::exists(dir / "extended.mod.json", ec)) en = shroudforge_runs(dir, is_server);
            m.enabled = en;
            add_or_update(std::move(m));
        };
        for (const auto& dir : list_subdirs(in.kiln_dir.empty() ? (in.game_dir / "kiln" / "eml" / "mods") : (in.kiln_dir / "eml" / "mods")))
            if (fs::exists(dir / "mod.json", ec)) scan_eml_dir(dir);

        // ShroudForge (<sf_root>/*)
        const bool allow_sf = dropin_loaders.count("shroudforge") != 0;
        for (const auto& dir : list_subdirs(sf_root)) {
            const bool has_ext = fs::exists(dir / "extended.mod.json", ec);
            const bool has_mod = fs::exists(dir / "mod.json", ec);
            const bool has_eml_lua = has_mod && fs::exists(dir / "src" / "mod.lua", ec);
            if (has_ext && is_sf_eml_launcher(dir)) {
                scan_eml_dir(dir);
                continue;
            }
            if (has_eml_lua) {
                scan_eml_dir(dir);
                continue;
            }
            if (!has_ext) continue;  // Flame/Enshwick/Shroudtopia folders are classified below
            KnownMod m;
            m.loader = "shroudforge";
            m.path = utf8(dir);
            m.installed = true;
            std::string side;
            enrich_from_folder("shroudforge", dir, m, side);
            add_alias(m, folder_name(dir));
            const std::string fn = lower_ascii(folder_name(dir));
            bool en = false;
            if (!global_off) {
                if (in.launch_backend == KILN_LAUNCH_BACKEND_KILN) {
                    if (has_sfi) {
                        en = !sfi_off && (sfi_active.count(lower_ascii(m.id)) != 0 || sfi_active.count(fn) != 0);
                    } else if (!has_profile || allow_sf) {
                        en = shroudforge_runs(dir, is_server);
                    }
                } else {
                    if (sf_state.runtime_off) en = false;
                    else if (sf_state_matches(sf_state.skipped_keys, m.id, fn, m.aliases)) en = false;
                    else if (sf_state_matches(sf_state.running_off_keys, m.id, fn, m.aliases)) en = true;
                    else en = shroudforge_runs(dir, is_server);
                }
            }
            m.enabled = en;
            add_or_update(std::move(m));
        }

        // Shared <game>/mods/* for Flame, Enshwick, Shroudtopia, and EML (when sf_root != <game>/mods)
        const fs::path game_mods = in.game_dir / "mods";
        const bool sf_is_game_mods = !sf_root.empty() && norm_path_key(sf_root) == norm_path_key(game_mods);
        for (const auto& dir : list_subdirs(game_mods)) {
            const std::string fn = lower_ascii(folder_name(dir));
            const bool has_flame = fs::exists(dir / "flame.json", ec);
            const bool has_ext = fs::exists(dir / "extended.mod.json", ec);
            const bool has_mod = fs::exists(dir / "mod.json", ec);
            const bool has_lua = has_mod && fs::exists(dir / "src" / "mod.lua", ec);
            const bool has_pack = fs::exists(dir / "pack.toml", ec);
            const bool has_init_lua = fs::exists(dir / "init.lua", ec);
            const bool has_st = fs::exists(dir / "shroudtopia.json", ec);

            if (!sf_is_game_mods && has_lua) {
                scan_eml_dir(dir);
                continue;
            }
            if (has_flame) {
                KnownMod m;
                m.loader = "flame";
                m.path = utf8(dir);
                m.installed = true;
                std::string side;
                enrich_from_folder("flame", dir, m, side);
                if (profile_ids.count("flame|" + lower_ascii(m.id)) == 0) {
                    m.enabled = !global_off && dropin_loaders.count("flame") != 0 && !fs::exists(dir / ".disabled", ec);
                    add_or_update(std::move(m));
                }
                continue;
            }
            if (fn != "enshwick" && !has_ext && !has_init_lua && !has_st && has_pack) {
                KnownMod m;
                m.loader = "enshwick";
                m.path = utf8(dir);
                m.installed = true;
                std::string side;
                enrich_from_folder("enshwick", dir, m, side);
                if (profile_ids.count("enshwick|" + lower_ascii(m.id)) == 0) {
                    m.enabled = !global_off && dropin_loaders.count("enshwick") != 0 &&
                                !(lower_ascii(side) == "server" && !is_server);
                    add_or_update(std::move(m));
                }
                continue;
            }
            if (has_mod && !has_ext && !has_lua && !has_pack && has_dll(dir)) {
                KnownMod m;
                m.loader = "shroudtopia";
                m.path = utf8(dir);
                m.installed = true;
                std::string side;
                enrich_from_folder("shroudtopia", dir, m, side);
                if (profile_ids.count("shroudtopia|" + lower_ascii(m.id)) == 0) {
                    m.enabled = !global_off && dropin_loaders.count("shroudtopia") != 0 && !fs::exists(dir / ".disabled", ec);
                    add_or_update(std::move(m));
                }
            }
        }

        // SET (<game>/shrouded_engine_tweaks/mods/*)
        for (const auto& dir : list_subdirs(in.game_dir / "shrouded_engine_tweaks" / "mods")) {
            if (!fs::exists(dir / "init.lua", ec)) continue;
            KnownMod m;
            m.loader = "set";
            m.path = utf8(dir);
            m.installed = true;
            std::string side;
            enrich_from_folder("set", dir, m, side);
            if (profile_ids.count("set|" + lower_ascii(m.id)) == 0) {
                m.enabled = !global_off && dropin_loaders.count("set") != 0 && !fs::exists(dir / ".disabled", ec);
                add_or_update(std::move(m));
            }
        }

        // Greeneye (<game>/greeneye/*)
        for (const auto& dir : list_subdirs(in.game_dir / "greeneye")) {
            if (!fs::exists(dir / "mod.json", ec)) continue;
            KnownMod m;
            m.loader = "greeneye";
            m.path = utf8(dir);
            m.installed = true;
            std::string side;
            enrich_from_folder("greeneye", dir, m, side);
            if (profile_ids.count("greeneye|" + lower_ascii(m.id)) == 0) {
                m.enabled = !global_off && dropin_loaders.count("greeneye") != 0 && !fs::exists(dir / ".disabled", ec);
                add_or_update(std::move(m));
            }
        }

        // ShroudLink (<game>/shroudlink_mods/*)
        for (const auto& dir : list_subdirs(in.game_dir / "shroudlink_mods")) {
            KnownMod m;
            m.loader = "shroudlink";
            m.path = utf8(dir);
            m.installed = true;
            std::string side;
            enrich_from_folder("shroudlink", dir, m, side);
            if (profile_ids.count("shroudlink|" + lower_ascii(m.id)) == 0) {
                m.enabled = !global_off && is_server && dropin_loaders.count("shroudlink") != 0 && !fs::exists(dir / ".disabled", ec);
                add_or_update(std::move(m));
            }
        }

        // Ember (<game>/ember/mods/*)
        for (const auto& dir : list_subdirs(in.game_dir / "ember" / "mods")) {
            KnownMod m;
            m.loader = "ember";
            m.path = utf8(dir);
            m.installed = true;
            std::string side;
            enrich_from_folder("ember", dir, m, side);
            if (profile_ids.count("ember|" + lower_ascii(m.id)) == 0) {
                m.enabled = !global_off && is_server && dropin_loaders.count("ember") != 0 && !fs::exists(dir / ".disabled", ec);
                add_or_update(std::move(m));
            }
        }

        // Enshrouded ModLoader (<game>/Mods/EnshroudedModLoader/*)
        for (const auto& dir : list_subdirs(in.game_dir / "Mods" / "EnshroudedModLoader")) {
            KnownMod m;
            m.loader = "dllmod";
            m.path = utf8(dir);
            m.installed = true;
            std::string side;
            enrich_from_folder("dllmod", dir, m, side);
            if (profile_ids.count("dllmod|" + lower_ascii(m.id)) == 0) {
                m.enabled = !global_off && dropin_loaders.count("dllmod") != 0 && !fs::exists(dir / ".disabled", ec);
                add_or_update(std::move(m));
            }
        }
    }

    // Deterministic order: loader, then lowercase id.
    std::sort(out.begin(), out.end(), [](const KnownMod& a, const KnownMod& b) {
        if (a.loader != b.loader) return a.loader < b.loader;
        return detail::lower_ascii(a.id) < detail::lower_ascii(b.id);
    });
    return out;
}

inline std::string to_json(const std::vector<KnownMod>& mods) {
    nlohmann::json arr = nlohmann::json::array();
    for (const auto& m : mods) {
        nlohmann::json o = nlohmann::json::object();
        o["id"] = m.id;
        o["loader"] = m.loader;
        o["name"] = m.name.empty() ? m.id : m.name;
        o["version"] = m.version;
        o["installed"] = m.installed;
        o["enabled"] = m.enabled;
        if (!m.aliases.empty()) o["aliases"] = m.aliases;
        arr.push_back(std::move(o));
    }
    return arr.dump();
}

inline std::vector<KnownMod> parse_json(std::string_view text) {
    std::vector<KnownMod> out;
    if (text.empty()) return out;
    try {
        const auto arr = nlohmann::json::parse(text);
        if (!arr.is_array()) return out;
        for (const auto& o : arr) {
            if (!o.is_object()) continue;
            KnownMod m;
            m.id = detail::jstr(o, "id");
            if (m.id.empty()) continue;
            m.loader = detail::lower_ascii(detail::jstr(o, "loader"));
            m.name = detail::jstr(o, "name");
            if (m.name.empty()) m.name = m.id;
            m.version = detail::jstr(o, "version");
            m.installed = o.contains("installed") && o["installed"].is_boolean() ? o["installed"].get<bool>() : true;
            m.enabled = o.contains("enabled") && o["enabled"].is_boolean() ? o["enabled"].get<bool>() : false;
            if (o.contains("aliases") && o["aliases"].is_array())
                for (const auto& a : o["aliases"])
                    if (a.is_string() && !a.get<std::string>().empty()) m.aliases.push_back(a.get<std::string>());
            out.push_back(std::move(m));
        }
    } catch (...) {
    }
    return out;
}

}  // namespace kiln::mod_inventory
