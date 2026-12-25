// SPDX-License-Identifier: MIT
// kiln-enshwick: the decisions that need no Windows call, so they are unit-tested on any machine
// (tests/logic_test.cpp). plugin.cpp gathers the facts (files, modules, the profile) and acts on the answers.
#pragma once

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <string>
#include <string_view>
#include <vector>

namespace kenshwick {

// What Enshwick's loader exports and what its powrprof.dll stub passes it (crates/runtime/stub/src/lib.rs,
// crates/runtime/start/src/lib.rs, Enshwick v1.0.0):
//   enshwick_start_v3(missing_forwards, release), release() -> 1 held until now / 2 hold ran out / 0 none.
// Enshwick's export name carries the contract's version. Releases up to 1.0.0-alpha.14 export
//   enshwick_start(stub_abi 2, missing_forwards, release), which a game's own copy of the loader may still be.
constexpr const char* kStartExport = "enshwick_start_v3";
constexpr const char* kAlphaStartExport = "enshwick_start";
constexpr uint32_t kStubAbi = 2;
// The first start export of those Kiln can call that `has` answers yes for, the current one first; nullptr for none.
template <class Has>
inline const char* start_export_of(Has&& has) {
    for (const char* name : {kStartExport, kAlphaStartExport})
        if (has(name)) return name;
    return nullptr;
}
// The stub holds the dedicated server's entry point at most this long (stub/src/gate.rs LONGEST_HOLD).
constexpr uint32_t kLongestHoldMs = 10000;
// The stub's per-process claim (stub/src/load.rs MUTEX_PREFIX + pid): the first holder starts the loader.
constexpr const wchar_t* kStubMutexPrefix = L"Local\\enshwick-stub-";
// Texts that only Enshwick's stub carries (its thread name and the loader path it loads).
constexpr const char* kStubMarkers[] = {"enshwick-loader-stub", "mods\\enshwick\\enshwick.dll"};
// The loader's own folder below <game>/mods; it is never a mod (loader start/library.rs folders()).
constexpr const char* kLoaderFolder = "enshwick";
// A folder Kiln copied into <game>/mods for the profile carries this file; other folders are never touched.
constexpr const char* kManagedMarker = ".kiln-managed";

// The release() answers, as the loader logs them (loader start.rs release_server).
enum class Hold : int { None = 0, Holding = 1, Expired = 2 };
inline uint32_t release_answer(Hold state) {
    return state == Hold::Holding ? 1u : state == Hold::Expired ? 2u : 0u;
}
// One atomic winner at the deadline: the loader cannot report "held" after the timeout won.
inline uint32_t release_hold(std::atomic<int>& state) {
    int expected = static_cast<int>(Hold::Holding);
    return state.compare_exchange_strong(expected, static_cast<int>(Hold::None)) ? 1u :
        release_answer(static_cast<Hold>(expected));
}
inline uint32_t expire_hold(std::atomic<int>& state) {
    int expected = static_cast<int>(Hold::Holding);
    return state.compare_exchange_strong(expected, static_cast<int>(Hold::Expired)) ? 2u :
        (expected == static_cast<int>(Hold::None) ? 1u : 2u);
}

inline std::string lower(std::string_view s) {
    std::string out(s);
    for (char& c : out)
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    return out;
}

// A name that can be one folder directly below <game>/mods: no separators, no "." / "..", no Windows-reserved
// characters or device names, no trailing dot or space, not the loader's own folder.
inline bool safe_folder_name(std::string_view name, std::string* why = nullptr) {
    auto fail = [&](const char* w) {
        if (why) *why = w;
        return false;
    };
    if (name.empty() || name.size() > 128) return fail("empty or longer than 128 characters");
    if (name == "." || name == "..") return fail("'.' or '..'");
    for (unsigned char c : name)
        if (c < 0x20 || c == '/' || c == '\\' || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' ||
            c == '>' || c == '|')
            return fail("a path separator or a character Windows does not allow");
    if (name.back() == '.' || name.back() == ' ') return fail("ends with a dot or a space");
    if (name.front() == '.') return fail("starts with a dot");
    const std::string l = lower(name);
    const std::string stem = l.substr(0, l.find('.'));
    static const char* kDevices[] = {"con", "prn", "aux", "nul", "com1", "com2", "com3", "com4", "com5", "com6",
                                     "com7", "com8", "com9", "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7",
                                     "lpt8", "lpt9"};
    for (const char* d : kDevices)
        if (stem == d) return fail("a Windows device name");
    if (l == kLoaderFolder) return fail("the name of Enshwick's loader folder");
    return true;
}

// What a mod folder holds, by Enshwick's rules (book: a DLL exporting enshwick_mod_abi/_query/_init/_ready, a Luau
// mod with main.luau, a data pack with pack.toml; a pack may carry main.luau as well).
enum class ModForm { Unknown, Dll, Luau, Pack };
inline const char* form_name(ModForm f) {
    switch (f) {
        case ModForm::Dll: return "dll";
        case ModForm::Luau: return "luau";
        case ModForm::Pack: return "pack";
        default: return "unknown";
    }
}
inline ModForm classify(bool has_pack_toml, bool has_main_luau, bool has_enshwick_dll) {
    if (has_enshwick_dll) return ModForm::Dll;
    if (has_pack_toml) return ModForm::Pack;
    if (has_main_luau) return ModForm::Luau;
    return ModForm::Unknown;
}

// Which loader DLL to run. "auto": the game's own copy (<game>/mods/enshwick/enshwick.dll, what the player's mods
// were installed with) when it is there, else the copy Kiln ships (<game>/kiln/plugins/enshwick/enshwick.dll).
enum class LoaderPick { None, Game, Bundled };
inline LoaderPick pick_loader(std::string_view preference, bool game_ok, bool bundled_ok) {
    const std::string p = lower(preference);
    if (p == "game") return game_ok ? LoaderPick::Game : LoaderPick::None;
    if (p == "bundled") return bundled_ok ? LoaderPick::Bundled : LoaderPick::None;
    if (game_ok) return LoaderPick::Game;
    if (bundled_ok) return LoaderPick::Bundled;
    return LoaderPick::None;
}

// The file next to the bundled loader that names what it was built from: the tag, then the commit
// (tools/build-runtime.sh writes it). The first line is the loader version Kiln logs and puts in its state file.
// The bundle ships kTagFile; kOldTagFile is the name before 0.2.0-dev.32.18, which a G-Portal server's FTP refused
// (most likely a "*version.txt" name filter), still read for older bundles and hand uploads.
constexpr const wchar_t* kTagFile = L"enshwick.tag";
constexpr const wchar_t* kOldTagFile = L"enshwick-version.txt";
// The first line of the first tag file that can be read (kTagFile, then kOldTagFile), without its line end; "" when
// neither can. read(name, &text) reads the file of that name next to the loader.
template <class Read>
inline std::string read_loader_tag(Read&& read) {
    for (const wchar_t* name : {kTagFile, kOldTagFile}) {
        std::string text;
        if (!read(name, &text)) continue;
        std::string line = text.substr(0, text.find('\n'));
        if (!line.empty() && line.back() == '\r') line.pop_back();
        return line;
    }
    return {};
}

// The version in the loader's first log line ("... Enshwick 1.0.0-alpha.14 starting on ..."; since 1.0.0 with
// " (ABI 1.0)" behind it, loader start/game.rs). Empty for any other line.
inline std::string started_version(std::string_view line) {
    constexpr std::string_view kName = "Enshwick ";
    const size_t on = line.find(" starting on ");
    const size_t at = on == std::string_view::npos ? on : line.rfind(kName, on);
    if (at == std::string_view::npos || at + kName.size() > on) return {};
    std::string_view v = line.substr(at + kName.size(), on - at - kName.size());
    v = v.substr(0, v.find(' '));
    return !v.empty() && v[0] >= '0' && v[0] <= '9' ? std::string(v) : std::string();
}

// Whether version `a` came before `b` (semver order, a leading "v" allowed: alpha.9 < alpha.14 < 1.0.0). False when
// either is no version.
inline bool older_version(std::string_view a, std::string_view b) {
    struct Version {
        std::vector<uint32_t> numbers;
        std::vector<std::string_view> pre;
    };
    const auto number = [](std::string_view s, uint32_t* out) {
        *out = 0;
        for (char c : s) {
            if (c < '0' || c > '9') return false;
            *out = *out * 10 + static_cast<uint32_t>(c - '0');
        }
        return !s.empty() && s.size() < 10;
    };
    const auto split = [](std::string_view s) {
        std::vector<std::string_view> out;
        for (size_t dot; (dot = s.find('.')) != std::string_view::npos; s.remove_prefix(dot + 1)) out.push_back(s.substr(0, dot));
        out.push_back(s);
        return out;
    };
    const auto parse = [&](std::string_view s, Version* v) {
        if (!s.empty() && s[0] == 'v') s.remove_prefix(1);
        s = s.substr(0, s.find('+'));
        const size_t dash = s.find('-');
        for (const auto part : split(s.substr(0, dash))) {
            uint32_t n;
            if (!number(part, &n)) return false;
            v->numbers.push_back(n);
        }
        if (dash != std::string_view::npos) v->pre = split(s.substr(dash + 1));
        return v->numbers.size() == 3;
    };
    Version x, y;
    if (!parse(a, &x) || !parse(b, &y)) return false;
    if (x.numbers != y.numbers) return x.numbers < y.numbers;
    if (x.pre.empty() || y.pre.empty()) return !x.pre.empty() && y.pre.empty();
    for (size_t i = 0; i < std::min(x.pre.size(), y.pre.size()); ++i) {
        uint32_t m, n;
        const bool mn = number(x.pre[i], &m), nn = number(y.pre[i], &n);
        if (mn && nn) {
            if (m != n) return m < n;
        } else if (mn != nn) {
            return mn;
        } else if (x.pre[i] != y.pre[i]) {
            return x.pre[i] < y.pre[i];
        }
    }
    return x.pre.size() < y.pre.size();
}

// The line kiln.log gets when the game folder's own Enshwick runs and is older than the one Kiln ships. `stub`: Enshwick's
// powrprof.dll is there too; left behind alone it would still keep Kiln from starting Enshwick.
inline std::string older_own_loader_note(std::string_view own, std::string_view shipped, bool stub) {
    if (!shipped.empty() && shipped[0] == 'v') shipped.remove_prefix(1);
    return "this game has its own Enshwick, " + std::string(own) + " (mods\\enshwick\\enshwick.dll). It is older than the " +
           std::string(shipped) + " Kiln brings, and it is the one that runs, so mods made for a newer Enshwick may not "
           "work. To change that, update it, or delete mods\\enshwick\\enshwick.dll" +
           (stub ? " and Enshwick's powrprof.dll" : "") + " so that Kiln's runs" +
           (own.find('-') != std::string_view::npos ? "; DLL mods built for an alpha then need a newer version too" : "");
}

// Why Kiln leaves Enshwick to its own stub. Empty: Kiln starts the loader.
struct StepAsideFacts {
    bool stub_loaded = false;      // a powrprof.dll from the game folder with Enshwick's stub markers is loaded
    bool stub_claimed = false;     // the stub's per-process mutex already exists
    bool loader_loaded = false;    // a module exporting a loader start function is already in the process
    bool claim_failed = false;     // Kiln could not create the claim itself
};
inline std::string step_aside_reason(const StepAsideFacts& f) {
    if (f.stub_loaded)
        return "Enshwick's own powrprof.dll is loaded in this process and starts the loader itself";
    if (f.stub_claimed) return "an Enshwick stub already claimed this process (Local\\enshwick-stub-<pid>)";
    if (f.loader_loaded) return "Enshwick's loader is already loaded in this process";
    if (f.claim_failed) return "the per-process claim could not be created, so the loader never starts twice";
    return {};
}

// Whether a mod-folder line means the mod will be in mods/ for the loader (copied, kept, in place, or installed there).
inline bool runs(std::string_view action) {
    return action == "copy" || action == "refresh" || action == "keep" || action == "in-place" || action == "run";
}
// The loader starts only when it has a mod to run, unless the config says "always": Enshwick with no mods only hooks
// the game (its hooks then cost Kiln the functions they cover).
inline bool should_start(size_t running_mods, bool always) { return running_mods > 0 || always; }
inline bool resolution_seen(std::string_view current, std::string_view before) {
    if (!before.empty() && current.starts_with(before)) current.remove_prefix(before.size());
    return current.find("entries found") != current.npos || current.find("runs vanilla") != current.npos;
}

// --- profile -> <game>/mods ---
// Enshwick's loader reads only <game>/mods (start/game.rs: game_dir.join("mods")). A profile's Enshwick entries live
// in Kiln's library, so the plugin copies each enabled one into <game>/mods/<folder>/ with a marker, refreshes it when
// the source changed, and removes copies the profile no longer enables. Folders without the marker belong to the
// player and are never changed.
struct Wanted {
    std::string folder;      // the folder name below <game>/mods
    std::string source;      // the library folder (UTF-8 path)
    std::string fingerprint; // of the source's files (names, sizes, times)
};
struct Existing {
    std::string folder;
    bool managed = false;       // caller validated the receipt, directory identity, snapshot and marker
    std::string source;         // the marker's source
    std::string fingerprint;    // the marker's fingerprint
};
enum class Act { Copy, Refresh, Keep, Remove, Conflict };
struct Action {
    Act act;
    std::string folder;
    std::string source;
    std::string fingerprint;
    std::string note;
};
inline const char* act_name(Act a) {
    switch (a) {
        case Act::Copy: return "copy";
        case Act::Refresh: return "refresh";
        case Act::Keep: return "keep";
        case Act::Remove: return "remove";
        default: return "conflict";
    }
}

inline std::vector<Action> plan_sync(const std::vector<Wanted>& wanted, const std::vector<Existing>& existing) {
    std::vector<Action> out;
    auto find = [&](const std::string& folder) -> const Existing* {
        const std::string l = lower(folder);
        for (const auto& e : existing)
            if (lower(e.folder) == l) return &e;
        return nullptr;
    };
    std::vector<std::string> taken;
    for (const auto& w : wanted) {
        const std::string l = lower(w.folder);
        if (std::find(taken.begin(), taken.end(), l) != taken.end()) {
            out.push_back({Act::Conflict, w.folder, w.source, w.fingerprint, "listed twice in the profile"});
            continue;
        }
        taken.push_back(l);
        const Existing* e = find(w.folder);
        if (!e) {
            out.push_back({Act::Copy, w.folder, w.source, w.fingerprint, ""});
        } else if (!e->managed) {
            out.push_back({Act::Conflict, w.folder, w.source, w.fingerprint,
                           "a folder of that name in mods/ was installed by hand; it runs, the profile's copy does not"});
        } else if (e->source != w.source || e->fingerprint != w.fingerprint) {
            out.push_back({Act::Refresh, w.folder, w.source, w.fingerprint, ""});
        } else {
            out.push_back({Act::Keep, w.folder, w.source, w.fingerprint, ""});
        }
    }
    for (const auto& e : existing) {
        if (!e.managed) continue;
        if (std::find(taken.begin(), taken.end(), lower(e.folder)) == taken.end())
            out.push_back({Act::Remove, e.folder, e.source, e.fingerprint, "no longer enabled in the profile"});
    }
    return out;
}

// Marker source prefix: "source=<path>" and "fingerprint=<hex>". The integration adds a copy identity and also
// requires an external receipt; parsing this prefix alone NEVER grants ownership of a folder.
inline std::string marker_text(const std::string& source, const std::string& fingerprint) {
    return "source=" + source + "\nfingerprint=" + fingerprint + "\n";
}
inline bool parse_marker(std::string_view text, std::string* source, std::string* fingerprint) {
    bool s = false, f = false;
    size_t at = 0;
    while (at < text.size()) {
        size_t end = text.find('\n', at);
        if (end == std::string_view::npos) end = text.size();
        std::string_view line = text.substr(at, end - at);
        if (!line.empty() && line.back() == '\r') line.remove_suffix(1);
        if (line.rfind("source=", 0) == 0) *source = std::string(line.substr(7)), s = true;
        else if (line.rfind("fingerprint=", 0) == 0) *fingerprint = std::string(line.substr(12)), f = true;
        at = end + 1;
    }
    return s && f;
}

// FNV-1a over "name|size|time" lines, sorted by name: cheap, and changes when any file is added, removed or rewritten.
struct FileStamp {
    std::string rel;
    uint64_t size = 0;
    uint64_t time = 0;
};
inline std::string fingerprint(std::vector<FileStamp> files) {
    std::sort(files.begin(), files.end(), [](const FileStamp& a, const FileStamp& b) { return a.rel < b.rel; });
    uint64_t h = 1469598103934665603ull;
    auto mix = [&](std::string_view s) {
        for (unsigned char c : s) h = (h ^ c) * 1099511628211ull;
    };
    for (const auto& f : files) {
        mix(lower(f.rel));
        mix("|" + std::to_string(f.size) + "|" + std::to_string(f.time) + "\n");
    }
    char buf[17];
    static const char* hex = "0123456789abcdef";
    for (int i = 15; i >= 0; --i, h >>= 4) buf[i] = hex[h & 15];
    buf[16] = 0;
    return buf;
}

// The lines worth copying from Enshwick's own log into kiln.log (the start, each mod's fate, the summary, problems).
// The loader writes "<time>Z <level> [<source>] <text>" (log.rs), levels lower-case.
inline bool worth_mirroring(std::string_view line) {
    static const char* keys[] = {"starting on", "initialised", "ready: ", "skipped", "not an Enshwick mod",
                                 "server's own code", "game build", "turned off", "arming", " error ", " warn ",
                                 "ERROR", "WARN"};
    for (const char* k : keys)
        if (line.find(k) != std::string_view::npos) return true;
    return false;
}

// Complete lines of `text` from byte `from` on; `from` moves past the last newline taken.
inline std::vector<std::string> new_lines(std::string_view text, size_t* from) {
    std::vector<std::string> out;
    size_t at = *from;
    while (at < text.size()) {
        const size_t end = text.find('\n', at);
        if (end == std::string_view::npos) break;
        std::string line(text.substr(at, end - at));
        if (!line.empty() && line.back() == '\r') line.pop_back();
        out.push_back(std::move(line));
        at = end + 1;
    }
    *from = at;
    return out;
}

}  // namespace kenshwick
