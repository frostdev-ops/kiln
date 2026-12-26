// SPDX-License-Identifier: MIT
// gate: exempt kiln record (Kiln's own marks and the names of its files; no game memory)
// The crash guard's rules (start_guard.h), free of Windows calls so tests/start_guard_test.cpp runs them on any host.
//
// Before a mod's start code runs, a small mark says which mod is starting; when the start returns (however it returns) the
// mark goes. A mark whose process is gone at the next start means the game stopped while that start was running. What
// happens then depends on what is known:
//   - Kiln saw the process crash (its crash note, below): the mod is skipped from this start on;
//   - it did not (a power cut, a killed process, a game closed while loading, a crash nobody could see): the mod is
//     started again and only watched. When its next start is cut off too, it is skipped. A start that goes through ends
//     the watch.
// A skipped mod stays skipped until its file changes or somebody clears it. The words say which of the two it was.
//
// A mod whose things a world could lose without it is never skipped (Env::kept_by): it is started all the same, and the
// log and the list say why.
//
// Layout, under <kiln>/state/start-guard/<client|server>/ (each side reads only its own):
//   <pid>-<process start>-<n>.json   one start that is running
//   <pid>-<process start>.crash      the process's crash note: made empty before its first mark, filled if it crashes
//   skipped.json                     "mods": the mods that are skipped; "watched": those that are started all the same
// Marks and the list are written whole (a temporary file, then a rename). A disk that takes no write means no guard, never
// no mod.
//
// Which mod is blamed:
//   - only marks of a process that is gone count, so two servers (or a second copy of the game) never read each other's;
//   - a crash on the thread of one of the starts is that start's alone;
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
#include <optional>
#include <string>
#include <system_error>
#include <utility>
#include <vector>

#include <nlohmann/json.hpp>

namespace kiln::start_guard {

// Why a mod is skipped: the numbers and words of kiln_start_guard.h (KILN_START_SKIPPED_*). Every loader says the same.
enum class Why : uint32_t { None = 0, Crashed = 1, CutOff = 2 };
inline constexpr const char* kCrashedReason = "skipped, the game crashed while it was starting";
inline constexpr const char* kCutOffReason =
    "skipped, its start was cut off twice (the game crashed, was closed or was ended)";
inline constexpr const char* reason_of(Why why) { return why == Why::Crashed ? kCrashedReason : kCutOffReason; }

// What a crashing process writes, in one write to a file it opened long before (start_guard.cpp).
struct CrashNote {
    uint32_t magic = 0;  // kMagic: a crash; anything else: none
    uint32_t code = 0;   // the exception
    uint32_t thread = 0;
    static constexpr uint32_t kMagic = 0x4843474Bu;
};

// What is about to start.
struct Subject {
    std::string kind;  // "native", "dllmod", "greeneye", "emf", "shroudtopia", "flame", "kiln"
    std::string id;
    std::string name;  // for the log and the lists; may be empty
    std::vector<std::filesystem::path> files;  // its DLLs or its package: a change in them lets it start again
    std::string fingerprint;                   // instead of files, when the caller already knows one
    std::vector<std::string> needed_by;        // mods that do not start without it: their things in a world count too
    bool hosts = false;                        // starts other mods from inside its own start
};

struct Skipped {
    std::string kind, id, name, hash, since;
    Why why = Why::Crashed;
    std::string file;     // the first of its files: once that is gone, the mod is too
    // of a watched one:
    std::string mark;     // the start that was cut off ("<pid>-<process start>-<n>"): it counts once, whoever reads it
    std::string tried;    // the process that started it again ("<pid>-<process start>")
    std::string kept_by;  // it is not skipped because of this world and these things of it ("3ad85aea: Big Forge")
};

// The mods that are skipped, and those that are only watched.
struct Lists {
    std::vector<Skipped> mods, watched;
};

struct Env {
    std::filesystem::path dir;  // <state>/start-guard/<side>
    uint32_t pid = 0;
    uint64_t started = 0;       // when this process started (0: unknown)
    std::function<bool(uint32_t pid, uint64_t started)> alive;
    std::function<uint32_t()> thread;
    std::function<std::string()> now;  // RFC 3339 UTC
    // Before the first mark: makes `file` ready to take this process's crash note. May be empty.
    std::function<void(const std::filesystem::path& file)> arm;
    // A world that could lose things of these mods if they were not there, and what ("3ad85aea: Big Forge"); "" when none
    // could. May be empty.
    std::function<std::string(const std::string& kind, const std::vector<std::string>& ids)> kept_by;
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
        std::map<std::string, CrashNote> notes;  // by process
        for (fs::directory_iterator it(env_.dir, ec), end; !ec && it != end; it.increment(ec)) {
            const fs::path p = it->path();
            const auto ext = p.extension();
            if (ext == ".tmp") {
                if (!writing(p)) junk.push_back(p);
                continue;
            }
            if (ext == ".crash") {
                const std::string process = utf8(p.stem());
                if (runs(process)) continue;
                notes[process] = read_note(p);
                junk.push_back(p);
                continue;
            }
            if (ext != ".json" || p.filename() == kListName) continue;
            Mark m;
            if (!read_mark(p, &m)) {  // cut off by a power cut, or not ours
                junk.push_back(p);
                continue;
            }
            if (runs(m.pid, m.started)) continue;
            dead.push_back(std::move(m));
        }

        // the innermost start of each thread; the ones around it were starting that one
        std::map<std::pair<std::string, uint32_t>, const Mark*> inner;
        for (const Mark& m : dead) {
            const Mark*& at = inner[{m.process(), m.thread}];
            if (!at || m.seq > at->seq) at = &m;
        }
        Lists lists = load();
        bool changed = false;
        for (const Mark& m : dead) {
            if (inner[{m.process(), m.thread}] != &m) continue;
            const auto note = notes.find(m.process());
            const bool crashed = note != notes.end() && note->second.magic == CrashNote::kMagic;
            // it crashed on the thread of another start: that one's crash, not this one's
            if (crashed && m.thread != note->second.thread && inner.count({m.process(), note->second.thread})) continue;
            const std::string shown = shown_of(m.mod.name, m.mod.id, m.mod.kind);
            if (m.hosts && !m.reports) {
                env_.log(true, shown + " was starting when the game stopped. It starts other mods from inside its own start and "
                               "did not say which, so it is not skipped");
                continue;
            }
            changed |= crashed ? blame(lists, m, Why::Crashed, shown) : cut_off(lists, m, shown);
        }
        // a mod that was removed is on neither list any more
        for (auto* list : {&lists.mods, &lists.watched}) {
            for (auto it = list->begin(); it != list->end();) {
                std::error_code unknown;
                if (it->file.empty() || fs::exists(path_of(it->file), unknown) || unknown) {
                    ++it;
                    continue;
                }
                env_.log(false, shown_of(it->name, it->id, it->kind) + ": it is not there any more, so it is off the skipped list");
                it = list->erase(it);
                changed = true;
            }
        }
        // a watched mod whose start went through: the process that tried it again is gone and left no mark of it
        for (auto it = lists.watched.begin(); it != lists.watched.end();) {
            const bool cut = std::any_of(dead.begin(), dead.end(),
                                         [&](const Mark& m) { return m.mod.kind == it->kind && m.mod.id == it->id; });
            if (cut || it->tried.empty() || runs(it->tried)) {
                ++it;
                continue;
            }
            env_.log(false, shown_of(it->name, it->id, it->kind) + ": its last start went through; it is not watched any more");
            it = lists.watched.erase(it);
            changed = true;
        }
        if (changed && !save(lists)) {
            // the marks stay, so the next start sees them again; this start goes by what it has in memory
            env_.log(true, "the crash guard could not write " + utf8(env_.dir / kListName) + " (a full or read-only disk?)");
            return;
        }
        for (const Mark& m : dead) fs::remove(m.path, ec);
        for (const auto& p : junk) fs::remove(p, ec);
    }

    // None: start it, then end(*ticket) when its start returns (*ticket 0: nothing was written down, because the disk took
    // no write). Else why it is skipped: do not start it.
    Why begin(const Subject& mod, uint64_t* ticket) {
        std::lock_guard lock(mu_);
        *ticket = 0;
        const std::string hash = !mod.fingerprint.empty() ? mod.fingerprint : fingerprint_of(mod.files);
        const std::string shown = shown_of(mod.name, mod.id, mod.kind);
        const std::string self = process_name(env_.pid, env_.started);
        Lists lists = load();
        const auto same = [&hash](const Skipped& s) { return hash.empty() || s.hash.empty() || hash == s.hash; };
        if (const Skipped* s = find(lists.mods, mod.kind, mod.id)) {
            const Skipped was = *s;
            erase(lists, mod.kind, mod.id);
            if (!same(was)) {
                env_.log(false, shown + ": its file changed since the start that did not finish; trying it again");
            } else {
                std::vector<std::string> ids{mod.id};
                ids.insert(ids.end(), mod.needed_by.begin(), mod.needed_by.end());
                const std::string world = env_.kept_by ? env_.kept_by(mod.kind, ids) : std::string();
                if (world.empty()) return was.why;
                Skipped watched = was;
                watched.kept_by = world;
                watched.tried = self;
                lists.watched.push_back(std::move(watched));
                env_.log(true, shown + ": " + (was.why == Why::Crashed ? "the game crashed while it was starting"
                                                                       : "its start was cut off twice") +
                               ", but it is started again, because a world could lose things of it (" + world + "). Update "
                               "the mod, or switch it off (Kiln then copies the world first)");
            }
            save(lists);
        } else if (Skipped* w = find(lists.watched, mod.kind, mod.id)) {
            if (!same(*w)) {
                erase(lists, mod.kind, mod.id);
                save(lists);
            } else if (w->tried != self) {
                w->tried = self;
                save(lists);
            }
        }

        const uint32_t thread = env_.thread();
        // a host that writes down a start of another mod is known to write all of them down
        for (auto& [n, open] : open_) {
            if (open.thread != thread || !open.body.value("hosts", false) || open.body.value("reports", false)) continue;
            open.body["reports"] = true;
            write(open.path, text_of_body(open.body));
        }
        const uint64_t seq = ++seq_;
        Open open;
        open.thread = thread;
        open.path = env_.dir / (self + "-" + std::to_string(seq) + ".json");
        open.body = {{"format", 1},      {"kind", mod.kind},       {"id", mod.id},     {"name", mod.name},
                     {"hash", hash},     {"pid", env_.pid},        {"started", env_.started},
                     {"thread", thread}, {"seq", seq},             {"at", env_.now()}, {"hosts", mod.hosts},
                     {"reports", false}, {"file", mod.files.empty() ? std::string() : utf8(mod.files.front())}};
        if (!armed_ && env_.arm) {  // before the first mark: a start that crashes has the note to write to
            std::error_code ec;
            std::filesystem::create_directories(env_.dir, ec);
            env_.arm(env_.dir / (self + ".crash"));
        }
        armed_ = true;
        if (!write(open.path, text_of_body(open.body))) return Why::None;
        open_.emplace(seq, std::move(open));
        *ticket = seq;
        return Why::None;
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
        return load().mods;
    }
    std::vector<Skipped> watched() {
        std::lock_guard lock(mu_);
        return load().watched;
    }

    // Try again: true when it was skipped. It starts at the next start (or when its loader starts it again). A watched one
    // is not watched any more.
    bool clear(const std::string& kind, const std::string& id) {
        std::lock_guard lock(mu_);
        Lists lists = load();
        const bool was = find(lists.mods, kind, id) != nullptr;
        if (!was && !find(lists.watched, kind, id)) return false;
        erase(lists, kind, id);
        save(lists);
        return was;
    }

private:
    static constexpr const char* kListName = "skipped.json";

    struct Mark {
        std::filesystem::path path;
        struct {
            std::string kind, id, name, hash, since, file;
        } mod;
        uint32_t pid = 0, thread = 0;
        uint64_t started = 0, seq = 0;
        bool hosts = false, reports = false;
        std::string process() const { return process_name(pid, started); }
        std::string name() const { return process() + "-" + std::to_string(seq); }
    };
    struct Open {
        std::filesystem::path path;
        nlohmann::json body;
        uint32_t thread = 0;
    };

    static std::string process_name(uint32_t pid, uint64_t started) {
        return std::to_string(pid) + "-" + std::to_string(started);
    }
    static std::string shown_of(const std::string& name, const std::string& id, const std::string& kind) {
        return (name.empty() ? id : name) + " (" + kind + ")";
    }
    static std::string text_of_body(const nlohmann::json& body) {
        return body.dump(-1, ' ', false, nlohmann::json::error_handler_t::replace);
    }

    // Whether a process of a mark or a note still runs (this one does).
    bool runs(uint32_t pid, uint64_t started) const {
        return (pid == env_.pid && started == env_.started) || env_.alive(pid, started);
    }
    bool runs(const std::string& process) const {  // "<pid>-<process start>"
        const size_t dash = process.find('-');
        if (dash == std::string::npos) return false;
        const uint64_t pid = digits(process.substr(0, dash));
        return pid != 0 && pid <= UINT32_MAX && runs(static_cast<uint32_t>(pid), digits(process.substr(dash + 1)));
    }
    // Whether another process may be writing this temporary file now ("<name>.<pid>.tmp").
    bool writing(const std::filesystem::path& tmp) const {
        const std::string pid = utf8(tmp.stem().extension());
        const uint64_t n = pid.empty() ? 0 : digits(pid.substr(1));
        return n != 0 && n <= UINT32_MAX && n != env_.pid && env_.alive(static_cast<uint32_t>(n), 0);
    }
    static uint64_t digits(const std::string& s) {  // 0: not a number
        uint64_t n = 0;
        if (s.empty() || s.size() > 20) return 0;
        for (const char c : s) {
            if (c < '0' || c > '9') return 0;
            n = n * 10 + static_cast<uint64_t>(c - '0');
        }
        return n;
    }
    static CrashNote read_note(const std::filesystem::path& file) {
        CrashNote note;
        std::ifstream in(file, std::ios::binary);
        char bytes[sizeof(CrashNote)];
        if (in && in.read(bytes, sizeof bytes)) std::memcpy(&note, bytes, sizeof note);
        return note;
    }

    // The mod is skipped from now on. True: the lists changed.
    bool blame(Lists& lists, const Mark& m, Why why, const std::string& shown) {
        Skipped s{m.mod.kind, m.mod.id, m.mod.name, m.mod.hash, m.mod.since, why, m.mod.file, {}, {}, {}};
        erase(lists, s.kind, s.id);
        lists.mods.push_back(std::move(s));
        env_.log(true, shown + ": " + reason_of(why) + " (" + m.mod.since + "). It is tried again when its file changes; to "
                       "try it at the next start press Try again in the launcher or on the Mods page, or delete " +
                       utf8(env_.dir / kListName));
        return true;
    }
    // Its start was cut off and nobody saw a crash: watched the first time, skipped the second.
    bool cut_off(Lists& lists, const Mark& m, const std::string& shown) {
        const Skipped* had = find(lists.watched, m.mod.kind, m.mod.id);
        const bool same = had && (had->hash == m.mod.hash || had->hash.empty() || m.mod.hash.empty());
        if (same && had->mark == m.name()) return false;  // another process read this mark first
        if (same) return blame(lists, m, had->why, shown);
        if (find(lists.mods, m.mod.kind, m.mod.id)) return false;  // skipped already, by another process that read it
        erase(lists, m.mod.kind, m.mod.id);
        lists.watched.push_back(
            {m.mod.kind, m.mod.id, m.mod.name, m.mod.hash, m.mod.since, Why::CutOff, m.mod.file, m.name(), {}, {}});
        env_.log(true, shown + ": its start was cut off (" + m.mod.since + "): the game was closed or ended, or it crashed "
                       "without a trace. It is started again; if that start is cut off too, it is skipped from then on");
        return true;
    }

    static std::string utf8(const std::filesystem::path& p) {
        const auto s = p.u8string();
        return std::string(reinterpret_cast<const char*>(s.data()), s.size());
    }
    static std::filesystem::path path_of(const std::string& utf8) {
        return std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(utf8.data()), utf8.size()));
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
        m->mod.file = text_of(j, "file");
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

    static Why why_of(const std::string& word) { return word == "cut-off" ? Why::CutOff : Why::Crashed; }

    // The lists as they are on disk now (the launcher or the player may have changed them), or what this start knows when
    // the disk did not take the last change.
    Lists load() const {
        if (unsaved_) return *unsaved_;
        Lists lists;
        const nlohmann::json j = parse(env_.dir / kListName);
        if (!j.is_object()) return lists;
        const auto read = [&j](const char* key, std::vector<Skipped>& to) {
            const auto mods = j.find(key);
            if (mods == j.end() || !mods->is_array()) return;
            for (const auto& e : *mods) {
                if (!e.is_object()) continue;
                Skipped s{text_of(e, "kind"), text_of(e, "id"), text_of(e, "name"), text_of(e, "hash"), text_of(e, "since"),
                          why_of(text_of(e, "why")), text_of(e, "file"), text_of(e, "mark"), text_of(e, "tried"),
                          text_of(e, "keptBy")};
                if (!s.kind.empty() && !s.id.empty()) to.push_back(std::move(s));
            }
        };
        read("mods", lists.mods);
        read("watched", lists.watched);
        return lists;
    }

    // False: the disk took no write; this start goes on with the lists in memory.
    bool save(const Lists& lists) {
        const bool ok = write_lists(lists);
        if (ok) unsaved_.reset();
        else unsaved_ = lists;
        return ok;
    }
    bool write_lists(const Lists& lists) {
        std::error_code ec;
        if (lists.mods.empty() && lists.watched.empty()) {
            std::filesystem::remove(env_.dir / kListName, ec);
            return !ec;
        }
        const auto entry = [](const Skipped& s) {
            nlohmann::json e = {{"kind", s.kind}, {"id", s.id},       {"name", s.name},
                                {"hash", s.hash}, {"since", s.since}, {"why", s.why == Why::Crashed ? "crashed" : "cut-off"}};
            if (!s.file.empty()) e["file"] = s.file;
            if (!s.mark.empty()) e["mark"] = s.mark;
            if (!s.tried.empty()) e["tried"] = s.tried;
            if (!s.kept_by.empty()) e["keptBy"] = s.kept_by;
            return e;
        };
        nlohmann::json doc = {{"format", 1}, {"mods", nlohmann::json::array()}};
        for (const auto& s : lists.mods) doc["mods"].push_back(entry(s));
        for (const auto& s : lists.watched) doc["watched"].push_back(entry(s));
        return write(env_.dir / kListName, doc.dump(2, ' ', false, nlohmann::json::error_handler_t::replace) + "\n");
    }

    static Skipped* find(std::vector<Skipped>& list, const std::string& kind, const std::string& id) {
        for (auto& s : list)
            if (s.kind == kind && s.id == id) return &s;
        return nullptr;
    }
    static void erase(Lists& lists, const std::string& kind, const std::string& id) {
        for (auto* list : {&lists.mods, &lists.watched})
            list->erase(std::remove_if(list->begin(), list->end(), [&](const Skipped& s) { return s.kind == kind && s.id == id; }),
                        list->end());
    }

    Env env_;
    std::mutex mu_;
    uint64_t seq_ = 0;
    std::map<uint64_t, Open> open_;
    bool armed_ = false;
    std::optional<Lists> unsaved_;  // the lists, while the disk does not take them
};

}  // namespace kiln::start_guard
