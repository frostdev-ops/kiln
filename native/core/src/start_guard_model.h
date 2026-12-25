// SPDX-License-Identifier: MIT
// The crash guard's rules (start_guard.h), free of Windows calls so tests/start_guard_test.cpp runs them on any host.
//
// Before a mod's start code runs, a small mark says which mod is starting; when the start returns (however it returns) the
// mark goes. A mark whose process is gone at the next start means the game stopped while that start was running: the mod
// is put on the skipped list, and stays there until its file changes or somebody clears it. A power cut, a killed process
// or a game closed while loading leaves a mark too, so the words are "may have crashed".
//
// Layout, under <kiln>/state/start-guard/<client|server>/ (each side reads only its own):
//   <pid>-<process start>-<n>.json   one start that is running
//   skipped.json                     the mods that are skipped
// Both are written whole (a temporary file, then a rename). A disk that takes no write means no guard, never no mod.
//
// Which mod is blamed:
//   - only marks of a process that is gone count, so two servers (or a second copy of the game) never read each other's;
//   - on one thread only the innermost start counts (a mod that was starting another one did nothing);
//   - two starts running on two threads both count: Kiln cannot tell which of them it was;
//   - a mod that starts other mods from inside its own start (hosts) is skipped only when it has written one of those
//     starts down, so it is known to do so for all of them; else a crash in a mod it starts would be taken for its own.
#pragma once

#include <algorithm>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <functional>
#include <map>
#include <mutex>
#include <set>
#include <string>
#include <system_error>
#include <tuple>
#include <utility>
#include <vector>

#include <nlohmann/json.hpp>

namespace kiln::start_guard {

// The words of the log, the launcher and the Mods page (ModCatalog and kiln-manage match on them).
inline constexpr const char* kReason = "skipped, the game may have crashed while it was starting";

// What is about to start.
struct Subject {
    std::string kind;  // "native", "dllmod", "greeneye", "emf", "shroudtopia", "flame", "kiln"
    std::string id;
    std::string name;  // for the log and the lists; may be empty
    std::vector<std::filesystem::path> files;  // its DLLs or its package: a change in them lets it start again
    std::string fingerprint;                   // instead of files, when the caller already knows one
    bool hosts = false;                        // starts other mods from inside its own start
};

struct Skipped {
    std::string kind, id, name, hash, since;
};

struct Env {
    std::filesystem::path dir;  // <state>/start-guard/<side>
    uint32_t pid = 0;
    uint64_t started = 0;       // when this process started (0: unknown)
    std::function<bool(uint32_t pid, uint64_t started)> alive;
    std::function<uint32_t()> thread;
    std::function<std::string()> now;  // RFC 3339 UTC
    std::function<void(bool warning, const std::string& text)> log;
};

// 64 bits over the files' bytes, as 16 hex digits; "" when one cannot be read. Not a signature: it only has to differ
// when a mod's file changes.
inline std::string fingerprint_of(std::vector<std::filesystem::path> files) {
    if (files.empty()) return {};
    std::sort(files.begin(), files.end());
    uint64_t h = 1469598103934665603ull;
    const auto mix = [&h](uint64_t v) { h = (h ^ v) * 1099511628211ull; h ^= h >> 29; };
    std::vector<char> buf(1 << 20);
    for (const auto& file : files) {
        std::ifstream in(file, std::ios::binary);
        if (!in) return {};
        uint64_t length = 0;
        while (in) {
            in.read(buf.data(), static_cast<std::streamsize>(buf.size()));
            const size_t n = static_cast<size_t>(in.gcount());
            if (!n) break;
            length += n;
            size_t i = 0;
            for (; i + 8 <= n; i += 8) {
                uint64_t w;
                std::memcpy(&w, buf.data() + i, 8);
                mix(w);
            }
            if (i < n) {
                uint64_t w = 0;
                std::memcpy(&w, buf.data() + i, n - i);
                mix(w);
            }
        }
        if (in.bad()) return {};
        mix(length);
    }
    char out[17];
    for (int i = 15; i >= 0; --i, h >>= 4) out[i] = "0123456789abcdef"[h & 15];
    out[16] = 0;
    return out;
}

class Guard {
public:
    explicit Guard(Env env) : env_(std::move(env)) {}

    // Once, before any mod's code runs: what the starts of processes that are gone say.
    void sweep() {
        std::lock_guard lock(mu_);
        namespace fs = std::filesystem;
        std::error_code ec;
        std::vector<Mark> dead;
        std::vector<fs::path> junk;
        for (fs::directory_iterator it(env_.dir, ec), end; !ec && it != end; it.increment(ec)) {
            const fs::path p = it->path();
            if (p.extension() == ".tmp") {
                junk.push_back(p);
                continue;
            }
            if (p.extension() != ".json" || p.filename() == kListName) continue;
            Mark m;
            if (!read_mark(p, &m)) {  // cut off by a power cut, or not ours
                junk.push_back(p);
                continue;
            }
            if ((m.pid == env_.pid && m.started == env_.started) || env_.alive(m.pid, m.started)) continue;
            dead.push_back(std::move(m));
        }
        for (const auto& p : junk) fs::remove(p, ec);
        if (dead.empty()) return;

        // the innermost start of each thread; the ones around it were starting that one
        std::map<std::tuple<uint32_t, uint64_t, uint32_t>, const Mark*> inner;
        for (const Mark& m : dead) {
            const Mark*& at = inner[{m.pid, m.started, m.thread}];
            if (!at || m.seq > at->seq) at = &m;
        }
        std::vector<Skipped> list = load();
        std::vector<fs::path> culprits;
        for (const Mark& m : dead) {
            const bool innermost = inner[{m.pid, m.started, m.thread}] == &m;
            if (!innermost) {
                fs::remove(m.path, ec);
                continue;
            }
            const std::string shown = m.mod.name.empty() ? m.mod.id : m.mod.name;
            if (m.hosts && !m.reports) {
                env_.log(true, shown + " (" + m.mod.kind + ") was starting when the game stopped. It starts other mods from "
                               "inside its own start and did not say which, so it is not skipped");
                fs::remove(m.path, ec);
                continue;
            }
            Skipped s{m.mod.kind, m.mod.id, m.mod.name, m.mod.hash, m.mod.since};
            erase(list, s.kind, s.id);
            list.push_back(s);
            cleared_.erase({s.kind, s.id});
            culprits.push_back(m.path);
            env_.log(true, shown + " (" + m.mod.kind + "): " + kReason + " (" + m.mod.since + "). It is tried again when its "
                           "file changes; to try it at the next start press Try again in the launcher or on the Mods page, or "
                           "delete " + utf8(env_.dir / kListName));
        }
        if (culprits.empty()) return;
        if (save(list)) {
            for (const auto& p : culprits) fs::remove(p, ec);
        } else {
            // the marks stay, so the next start sees them again; this start skips from memory
            for (const auto& s : list) memory_[{s.kind, s.id}] = s;
            env_.log(true, "the crash guard could not write " + utf8(env_.dir / kListName) + " (a full or read-only disk?)");
        }
    }

    // False: skip this mod. True: start it, then end(*ticket) when its start returns (*ticket 0: nothing was written
    // down, because the disk took no write).
    bool begin(const Subject& mod, uint64_t* ticket) {
        std::lock_guard lock(mu_);
        *ticket = 0;
        const std::string hash = !mod.fingerprint.empty() ? mod.fingerprint : fingerprint_of(mod.files);
        std::vector<Skipped> list = load();
        if (const Skipped* s = find(list, mod.kind, mod.id)) {
            if (hash.empty() || s->hash.empty() || hash == s->hash) return false;
            env_.log(false, (mod.name.empty() ? mod.id : mod.name) + " (" + mod.kind + "): its file changed since the start "
                            "that did not finish; trying it again");
            erase(list, mod.kind, mod.id);
            forget(list, mod.kind, mod.id);
        }

        const uint32_t thread = env_.thread();
        // a host that writes down a start of another mod is known to write all of them down
        for (auto& [n, open] : open_) {
            if (open.thread != thread || !open.body.value("hosts", false) || open.body.value("reports", false)) continue;
            open.body["reports"] = true;
            write(open.path, open.body.dump());
        }
        const uint64_t seq = ++seq_;
        Open open;
        open.thread = thread;
        open.path = env_.dir / (std::to_string(env_.pid) + "-" + std::to_string(env_.started) + "-" + std::to_string(seq) + ".json");
        open.body = {{"format", 1},      {"kind", mod.kind},       {"id", mod.id},     {"name", mod.name},
                     {"hash", hash},     {"pid", env_.pid},        {"started", env_.started},
                     {"thread", thread}, {"seq", seq},             {"at", env_.now()}, {"hosts", mod.hosts},
                     {"reports", false}};
        if (!write(open.path, open.body.dump(-1, ' ', false, nlohmann::json::error_handler_t::replace))) return true;
        open_.emplace(seq, std::move(open));
        *ticket = seq;
        return true;
    }

    void end(uint64_t ticket) {
        std::lock_guard lock(mu_);
        const auto it = open_.find(ticket);
        if (it == open_.end()) return;
        std::error_code ec;
        std::filesystem::remove(it->second.path, ec);
        open_.erase(it);
    }

    // Kiln stops the start itself: nothing that is starting is blamed.
    void abandon() {
        std::lock_guard lock(mu_);
        std::error_code ec;
        for (const auto& [n, open] : open_) std::filesystem::remove(open.path, ec);
        open_.clear();
    }

    std::vector<Skipped> skipped() {
        std::lock_guard lock(mu_);
        return load();
    }

    // Try again: true when it was on the list. It starts at the next start (or when its loader starts it again).
    bool clear(const std::string& kind, const std::string& id) {
        std::lock_guard lock(mu_);
        std::vector<Skipped> list = load();
        if (!find(list, kind, id)) return false;
        erase(list, kind, id);
        forget(list, kind, id);
        return true;
    }

private:
    static constexpr const char* kListName = "skipped.json";

    struct Mark {
        std::filesystem::path path;
        struct {
            std::string kind, id, name, hash, since;
        } mod;
        uint32_t pid = 0, thread = 0;
        uint64_t started = 0, seq = 0;
        bool hosts = false, reports = false;
    };
    struct Open {
        std::filesystem::path path;
        nlohmann::json body;
        uint32_t thread = 0;
    };

    static std::string utf8(const std::filesystem::path& p) {
        const auto s = p.u8string();
        return std::string(reinterpret_cast<const char*>(s.data()), s.size());
    }

    static std::string text_of(const nlohmann::json& j, const char* key) {
        const auto it = j.find(key);
        return it != j.end() && it->is_string() ? it->get<std::string>() : std::string();
    }
    static uint64_t number_of(const nlohmann::json& j, const char* key) {
        const auto it = j.find(key);
        return it != j.end() && it->is_number_unsigned() ? it->get<uint64_t>() : 0;
    }
    static bool flag_of(const nlohmann::json& j, const char* key) {
        const auto it = j.find(key);
        return it != j.end() && it->is_boolean() && it->get<bool>();
    }

    static nlohmann::json parse(const std::filesystem::path& file) {
        std::ifstream in(file, std::ios::binary);
        if (!in) return nlohmann::json();
        std::string text;
        char buf[4096];
        while (in && text.size() < (1u << 20)) {
            in.read(buf, sizeof buf);
            text.append(buf, static_cast<size_t>(in.gcount()));
        }
        nlohmann::json j = nlohmann::json::parse(text, nullptr, false);
        return j.is_object() ? j : nlohmann::json();
    }

    static bool read_mark(const std::filesystem::path& file, Mark* m) {
        const nlohmann::json j = parse(file);
        if (!j.is_object()) return false;
        m->path = file;
        m->mod.kind = text_of(j, "kind");
        m->mod.id = text_of(j, "id");
        m->mod.name = text_of(j, "name");
        m->mod.hash = text_of(j, "hash");
        m->mod.since = text_of(j, "at");
        m->pid = static_cast<uint32_t>(number_of(j, "pid"));
        m->started = number_of(j, "started");
        m->thread = static_cast<uint32_t>(number_of(j, "thread"));
        m->seq = number_of(j, "seq");
        m->hosts = flag_of(j, "hosts");
        m->reports = flag_of(j, "reports");
        return !m->mod.kind.empty() && !m->mod.id.empty() && m->pid != 0;
    }

    // A temporary file, then a rename over the old one.
    bool write(const std::filesystem::path& file, const std::string& text) {
        namespace fs = std::filesystem;
        std::error_code ec;
        fs::create_directories(file.parent_path(), ec);
        fs::path tmp = file;
        tmp += "." + std::to_string(env_.pid) + ".tmp";
        {
            std::ofstream out(tmp, std::ios::binary | std::ios::trunc);
            if (!out) return false;
            out.write(text.data(), static_cast<std::streamsize>(text.size()));
            out.flush();
            out.close();
            if (out.fail()) {
                fs::remove(tmp, ec);
                return false;
            }
        }
        fs::rename(tmp, file, ec);
        if (ec) {
            std::error_code gone;
            fs::remove(tmp, gone);
            return false;
        }
        return true;
    }

    // The list as it is on disk now (the launcher or the player may have changed it), with what this start knows.
    std::vector<Skipped> load() {
        std::vector<Skipped> list;
        const nlohmann::json j = parse(env_.dir / kListName);
        if (j.is_object()) {
            const auto mods = j.find("mods");
            if (mods != j.end() && mods->is_array()) {
                for (const auto& e : *mods) {
                    if (!e.is_object()) continue;
                    Skipped s{text_of(e, "kind"), text_of(e, "id"), text_of(e, "name"), text_of(e, "hash"), text_of(e, "since")};
                    if (!s.kind.empty() && !s.id.empty() && !cleared_.count({s.kind, s.id})) list.push_back(std::move(s));
                }
            }
        }
        for (const auto& [key, s] : memory_)
            if (!find(list, s.kind, s.id)) list.push_back(s);
        return list;
    }

    bool save(const std::vector<Skipped>& list) {
        std::error_code ec;
        if (list.empty()) {
            std::filesystem::remove(env_.dir / kListName, ec);
            return !ec;
        }
        nlohmann::json mods = nlohmann::json::array();
        for (const auto& s : list)
            mods.push_back({{"kind", s.kind}, {"id", s.id}, {"name", s.name}, {"hash", s.hash}, {"since", s.since}});
        const nlohmann::json doc = {{"format", 1}, {"mods", mods}};
        return write(env_.dir / kListName, doc.dump(2, ' ', false, nlohmann::json::error_handler_t::replace) + "\n");
    }

    // One mod left the list: written, and remembered for this start even when the disk refuses the write.
    void forget(const std::vector<Skipped>& list, const std::string& kind, const std::string& id) {
        memory_.erase({kind, id});
        cleared_.insert({kind, id});
        if (save(list)) cleared_.erase({kind, id});
    }

    static const Skipped* find(const std::vector<Skipped>& list, const std::string& kind, const std::string& id) {
        for (const auto& s : list)
            if (s.kind == kind && s.id == id) return &s;
        return nullptr;
    }
    static void erase(std::vector<Skipped>& list, const std::string& kind, const std::string& id) {
        list.erase(std::remove_if(list.begin(), list.end(), [&](const Skipped& s) { return s.kind == kind && s.id == id; }),
                   list.end());
    }

    Env env_;
    std::mutex mu_;
    uint64_t seq_ = 0;
    std::map<uint64_t, Open> open_;
    std::map<std::pair<std::string, std::string>, Skipped> memory_;  // skipped, but the list could not be written
    std::set<std::pair<std::string, std::string>> cleared_;          // cleared, but the list could not be written
};

}  // namespace kiln::start_guard
