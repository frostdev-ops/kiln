// SPDX-License-Identifier: MIT
#include "start_guard.h"

#include <atomic>
#include <cstring>

#include "common.h"
#include "log.h"
#include "services/kiln_start_guard.h"

namespace kiln::start_guard {
namespace {

Guard* g_guard = nullptr;  // made once at boot, never destroyed: a mod's start may run at any time

uint64_t creation_time(HANDLE process) {
    FILETIME created{}, exited{}, kernel{}, user{};
    if (!GetProcessTimes(process, &created, &exited, &kernel, &user)) return 0;
    return (static_cast<uint64_t>(created.dwHighDateTime) << 32) | created.dwLowDateTime;
}

// Whether the process that wrote a mark still runs. A pid is used again, so its start time must match too.
bool alive(uint32_t pid, uint64_t started) {
    HANDLE process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (!process) return GetLastError() == ERROR_ACCESS_DENIED;  // there, and not ours to ask
    DWORD code = 0;
    const bool running = GetExitCodeProcess(process, &code) && code == STILL_ACTIVE &&
                         (!started || creation_time(process) == started);
    CloseHandle(process);
    return running;
}

// ---- the crash note: what this process writes when it crashes ----
// The file is opened before the first mod starts; a crash then costs one write of twelve bytes to it: no memory, no lock,
// nothing of Kiln's or the game's is read. A fault that Kiln's own guards catch never comes here (that start returned and
// the mod failed). Nor does an end without an unhandled exception (abort, __fastfail, a kill, a power cut), or a crash after
// the game put a filter of its own in this one's place: such a start is only "cut off".
std::atomic<HANDLE> g_note{nullptr};
std::atomic<bool> g_crashed{false};
std::atomic<LPTOP_LEVEL_EXCEPTION_FILTER> g_prev_filter{nullptr};

void arm(const std::filesystem::path& file) {
    const HANDLE h = CreateFileW(file.c_str(), GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                                 CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h != INVALID_HANDLE_VALUE) g_note.store(h, std::memory_order_release);
}

void write_note(uint32_t magic, uint32_t code) {
    const HANDLE file = g_note.load(std::memory_order_acquire);
    if (!file) return;
    CrashNote note;
    note.magic = magic;
    note.code = code;
    note.thread = GetCurrentThreadId();
    OVERLAPPED from_the_start{};
    DWORD wrote = 0;
    WriteFile(file, &note, sizeof note, &wrote, &from_the_start);
}

LONG WINAPI crash_filter(EXCEPTION_POINTERS* ep) {
    const bool first = !g_crashed.exchange(true);
    if (first) write_note(CrashNote::kMagic, ep && ep->ExceptionRecord ? ep->ExceptionRecord->ExceptionCode : 0);
    const LPTOP_LEVEL_EXCEPTION_FILTER prev = g_prev_filter.load(std::memory_order_acquire);
    const LONG answer = prev ? prev(ep) : EXCEPTION_CONTINUE_SEARCH;
    if (first && answer == EXCEPTION_CONTINUE_EXECUTION) {  // the filter before it saved the process: no crash
        write_note(0, 0);
        g_crashed.store(false);
    }
    return answer;
}

Subject subject_of(const KilnStartMod& m) {
    Subject s;
    s.kind = sv(m.kind);
    s.id = sv(m.id);
    s.name = sv(m.name);
    s.fingerprint = sv(m.fingerprint);
    s.hosts = (m.flags & KILN_START_HOSTS) != 0;
    for (uint32_t i = 0; i < m.file_count; ++i)
        if (const std::string_view f = sv(m.files[i]); !f.empty()) s.files.emplace_back(to_wide(f));
    for (uint32_t i = 0; i < m.needed_by_count; ++i)
        if (const std::string_view id = sv(m.needed_by[i]); !id.empty()) s.needed_by.emplace_back(id);
    return s;
}

KilnResult KILN_CALL api_begin(const KilnStartMod* mod, uint64_t* ticket, uint32_t* skip) {
    if (ticket) *ticket = 0;
    if (skip) *skip = 0;
    if (!mod || mod->size < sizeof(KilnStartMod) || !ticket || !skip || mod->file_count > 64 ||
        (mod->file_count && !mod->files) || mod->needed_by_count > 1024 || (mod->needed_by_count && !mod->needed_by) ||
        sv(mod->kind).empty() || sv(mod->id).empty())
        return KILN_ERR_INVALID_ARGUMENT;
    if (!g_guard) return KILN_ERR_UNAVAILABLE;
    try {
        *skip = static_cast<uint32_t>(g_guard->begin(subject_of(*mod), ticket));
    } catch (const std::exception& e) {
        KLOG_W("crash guard: %s", e.what());
        return KILN_ERR_INTERNAL;
    }
    return KILN_OK;
}

KilnResult KILN_CALL api_end(uint64_t ticket) {
    if (!g_guard) return KILN_ERR_UNAVAILABLE;
    if (ticket) g_guard->end(ticket);
    return KILN_OK;
}

KilnResult KILN_CALL api_count(uint32_t* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    *out = static_cast<uint32_t>(skipped().size());
    return KILN_OK;
}

void cut(char* to, size_t cap, const std::string& from) {
    size_t n = from.size() < cap - 1 ? from.size() : cap - 1;
    while (n && n < from.size() && (static_cast<unsigned char>(from[n]) & 0xC0) == 0x80) --n;  // whole characters
    std::memcpy(to, from.data(), n);
    to[n] = 0;
}

KilnResult KILN_CALL api_get(uint32_t index, KilnSkippedMod* out) {
    if (!out || out->size < sizeof(KilnSkippedMod)) return KILN_ERR_INVALID_ARGUMENT;
    const std::vector<Skipped> list = skipped();
    if (index >= list.size()) return KILN_ERR_NOT_FOUND;
    cut(out->kind, sizeof out->kind, list[index].kind);
    cut(out->id, sizeof out->id, list[index].id);
    cut(out->name, sizeof out->name, list[index].name);
    cut(out->since, sizeof out->since, list[index].since);
    out->why = static_cast<uint32_t>(list[index].why);
    return KILN_OK;
}

KilnResult KILN_CALL api_clear(KilnStr kind, KilnStr id) {
    if (sv(kind).empty() || sv(id).empty()) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_guard) return KILN_ERR_UNAVAILABLE;
    if (!g_guard->clear(std::string(sv(kind)), std::string(sv(id)))) return KILN_ERR_NOT_FOUND;
    KLOG_I("crash guard: %.*s (%.*s) is taken off the skipped list; it is tried at its next start", static_cast<int>(id.len),
           id.ptr, static_cast<int>(kind.len), kind.ptr);
    return KILN_OK;
}

KilnResult KILN_CALL api_crashing(uint32_t code) {
    if (!g_guard) return KILN_ERR_UNAVAILABLE;
    if (!g_crashed.exchange(true)) write_note(CrashNote::kMagic, code);
    return KILN_OK;
}

const KilnStartGuardApi kApi{{sizeof(KilnStartGuardApi), KILN_START_GUARD_VERSION},
                             &api_begin,
                             &api_end,
                             &api_count,
                             &api_get,
                             &api_clear,
                             &api_crashing};

static_assert(static_cast<uint32_t>(Why::Crashed) == KILN_START_SKIPPED_CRASHED &&
              static_cast<uint32_t>(Why::CutOff) == KILN_START_SKIPPED_CUT_OFF);

}  // namespace

void init(bool server, KeptBy kept_by) {
    if (g_guard) return;
    Env env;
    env.dir = paths().state / L"start-guard" / (server ? L"server" : L"client");
    env.pid = GetCurrentProcessId();
    env.started = creation_time(GetCurrentProcess());
    env.alive = &alive;
    env.thread = [] { return static_cast<uint32_t>(GetCurrentThreadId()); };
    env.now = [] { return utc_now(); };
    env.arm = &arm;
    env.kept_by = std::move(kept_by);
    env.log = [](bool warning, const std::string& text) {
        if (warning) KLOG_W("crash guard: %s", text.c_str());
        else KLOG_I("crash guard: %s", text.c_str());
    };
    g_guard = new Guard(std::move(env));
    try {
        g_guard->sweep();
    } catch (const std::exception& e) {
        KLOG_W("crash guard: could not read what the last start left (%s)", e.what());
    }
    g_prev_filter.store(SetUnhandledExceptionFilter(&crash_filter), std::memory_order_release);
}

const void* table() { return &kApi; }

void abandon() {
    if (g_guard) g_guard->abandon();
}

std::vector<Skipped> skipped() {
    if (!g_guard) return {};
    try {
        return g_guard->skipped();
    } catch (const std::exception&) {
        return {};
    }
}

Start::Start(const Subject& mod) {
    if (!g_guard) return;
    try {
        why_ = g_guard->begin(mod, &ticket_);
    } catch (const std::exception& e) {
        KLOG_W("crash guard: %s", e.what());
    }
}

Start::~Start() {
    if (g_guard && ticket_) g_guard->end(ticket_);
}

}  // namespace kiln::start_guard
