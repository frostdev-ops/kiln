// SPDX-License-Identifier: MIT
// Host tests of the crash guard's rules (src/start_guard_model.h): a start that never returned is skipped at the next one,
// and only that one. A "process" here is a Guard object with its own pid; it "dies" when the test drops it without end()
// and takes its pid out of the live set. No Wine or game.
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <memory>
#include <set>
#include <string>

#include "start_guard_model.h"

namespace fs = std::filesystem;
using kiln::start_guard::Env;
using kiln::start_guard::Guard;
using kiln::start_guard::Subject;

namespace {

int failures = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "ok  " : "FAIL", what);
    failures += !ok;
}

std::set<uint32_t> g_live;
uint32_t g_thread = 1;
std::string g_log;
fs::path g_root;

std::unique_ptr<Guard> process(uint32_t pid, const std::string& side = "client") {
    g_live.insert(pid);
    Env env;
    env.dir = g_root / "start-guard" / side;
    env.pid = pid;
    env.started = 1000 + pid;
    env.alive = [](uint32_t p, uint64_t started) { return g_live.count(p) && started == 1000 + p; };
    env.thread = [] { return g_thread; };
    env.now = [] { return std::string("2026-12-25T12:00:00Z"); };
    env.log = [](bool, const std::string& text) { g_log += text + "\n"; };
    auto g = std::make_unique<Guard>(std::move(env));
    g->sweep();
    return g;
}

void die(std::unique_ptr<Guard>& g, uint32_t pid) {
    g.reset();
    g_live.erase(pid);
}

void write(const fs::path& file, const std::string& text) {
    fs::create_directories(file.parent_path());
    std::ofstream(file, std::ios::binary) << text;
}

Subject mod(const std::string& id, bool hosts = false) {
    Subject s;
    s.kind = "native";
    s.id = id;
    s.name = id;
    s.files = {g_root / (id + ".dll")};
    if (!fs::exists(s.files[0])) write(s.files[0], "first version of " + id);
    s.hosts = hosts;
    return s;
}

bool starts(Guard& g, const Subject& s) {
    uint64_t ticket = 0;
    const bool go = g.begin(s, &ticket);
    if (go) g.end(ticket);
    return go;
}

bool listed(Guard& g, const std::string& id) {
    for (const auto& s : g.skipped())
        if (s.id == id) return true;
    return false;
}

void fresh(const char* name) {
    g_root = fs::temp_directory_path() / ("kiln-start-guard-test-" + std::string(name));
    fs::remove_all(g_root);
    fs::create_directories(g_root);
    g_live.clear();
    g_log.clear();
    g_thread = 1;
}

// a game without mods: the guard reads and leaves the disk as it was
void idle() {
    fresh("idle");
    auto a = process(10);
    check(a->skipped().empty(), "nothing is skipped on a fresh install");
    check(fs::is_empty(g_root), "with no mod to start, nothing is written");
}

void crash_then_skip() {
    fresh("crash");
    auto a = process(10);
    uint64_t t = 0;
    check(a->begin(mod("boom"), &t) && t != 0, "a first start is written down");
    die(a, 10);
    auto b = process(11);
    check(listed(*b, "boom"), "the next start lists the mod that never returned");
    check(g_log.find("skipped, the game may have crashed while it was starting") != std::string::npos, "and says so");
    check(!starts(*b, mod("boom")), "it is skipped");
    check(starts(*b, mod("other")), "other mods start");
    die(b, 11);
    auto c = process(12);
    check(!starts(*c, mod("boom")), "and stays skipped at later starts");
    check(!listed(*c, "other"), "a start that returned left nothing");
}

void changed_file() {
    fresh("changed");
    auto a = process(10);
    uint64_t t = 0;
    a->begin(mod("boom"), &t);
    die(a, 10);
    write(g_root / "boom.dll", "second version of boom");  // changed before the next start looked
    auto b = process(11);
    check(listed(*b, "boom"), "the list holds the version that was starting");
    check(starts(*b, mod("boom")), "a changed file is tried again");
    check(!listed(*b, "boom") && g_log.find("its file changed") != std::string::npos, "and leaves the list");
}

void try_again() {
    fresh("retry");
    auto a = process(10);
    uint64_t t = 0;
    a->begin(mod("boom"), &t);
    die(a, 10);
    auto b = process(11);
    check(b->clear("native", "boom"), "Try again takes it off the list");
    check(!b->clear("native", "boom"), "once");
    check(starts(*b, mod("boom")), "and it starts");
    die(b, 11);
    auto c = process(12);
    check(!listed(*c, "boom"), "for good");
}

void removed_by_hand() {
    fresh("byhand");
    auto a = process(10);
    uint64_t t = 0;
    a->begin(mod("boom"), &t);
    die(a, 10);
    auto b = process(11);
    fs::remove(g_root / "start-guard" / "client" / "skipped.json");
    check(starts(*b, mod("boom")), "deleting skipped.json is Try again for every mod");
}

void two_processes() {
    fresh("two");
    auto a = process(10);
    uint64_t t = 0;
    a->begin(mod("slow"), &t);
    auto b = process(11);
    check(!listed(*b, "slow") && starts(*b, mod("slow")), "a start still running in another process is not read");
    die(a, 10);
    auto server = process(12, "server");
    check(!listed(*server, "slow"), "the server never reads the client's");
    auto c = process(13);
    check(listed(*c, "slow"), "once that process is gone, its own side does");
}

void reused_pid() {
    fresh("pid");
    auto a = process(10);
    uint64_t t = 0;
    a->begin(mod("boom"), &t);
    a.reset();  // gone; another process gets pid 10 (same pid, another start time)
    g_live = {10};
    Env env;
    env.dir = g_root / "start-guard" / "client";
    env.pid = 11;
    env.started = 77;
    env.alive = [](uint32_t p, uint64_t started) { return p == 10 && started == 555; };
    env.thread = [] { return 1u; };
    env.now = [] { return std::string("x"); };
    env.log = [](bool, const std::string&) {};
    Guard b(std::move(env));
    b.sweep();
    check(listed(b, "boom"), "a used-again pid does not keep a dead start alive");
}

void nested_and_threads() {
    fresh("nested");
    auto a = process(10);
    uint64_t outer = 0, inner = 0, other = 0;
    a->begin(mod("loader"), &outer);
    a->begin(mod("child"), &inner);
    g_thread = 2;
    a->begin(mod("beside"), &other);
    die(a, 10);
    auto b = process(11);
    check(listed(*b, "child") && !listed(*b, "loader"), "on one thread only the innermost start is blamed");
    check(listed(*b, "beside"), "starts running on two threads are both blamed");
}

void hosts() {
    fresh("host-silent");
    auto a = process(10);
    uint64_t t = 0;
    a->begin(mod("host", true), &t);
    die(a, 10);
    auto b = process(11);
    check(!listed(*b, "host") && starts(*b, mod("host", true)), "a host that wrote no start down is not skipped");
    check(g_log.find("so it is not skipped") != std::string::npos, "and the log says why");

    fresh("host-reporting");
    a = process(10);
    uint64_t host = 0, child = 0;
    a->begin(mod("host", true), &host);
    a->begin(mod("child"), &child);
    a->end(child);
    die(a, 10);
    b = process(11);
    check(listed(*b, "host") && !listed(*b, "child"), "a host that writes its mods' starts down is blamed for its own crash");

    fresh("host-child");
    a = process(10);
    a->begin(mod("host", true), &host);
    a->begin(mod("child"), &child);
    die(a, 10);
    b = process(11);
    check(!listed(*b, "host") && listed(*b, "child"), "and a crash in a mod it starts is that mod's");
}

void disk_refuses() {
    fresh("full");
    write(g_root / "start-guard", "a file where the folder should be");
    auto a = process(10);
    uint64_t t = 7;
    check(a->begin(mod("fine"), &t) && t == 0, "a disk that takes no mark: the mod starts, nothing written down");
    a->end(t);

    fresh("list");
    auto b = process(20);
    b->begin(mod("boom"), &t);
    die(b, 20);
    fs::create_directories(g_root / "start-guard" / "client" / "skipped.json" / "x");  // the list cannot be written
    auto c = process(21);
    check(!starts(*c, mod("boom")), "the list cannot be written: skipped from memory this start");
    die(c, 21);
    fs::remove_all(g_root / "start-guard" / "client" / "skipped.json");
    auto d = process(22);
    check(!starts(*d, mod("boom")), "and the mark was kept, so the next start skips it too");
}

void power_cut_and_abandon() {
    fresh("cut");
    write(g_root / "start-guard" / "client" / "9-1009-1.json", "{\"kind\":\"nat");
    write(g_root / "start-guard" / "client" / "9-1009-2.json", "");
    write(g_root / "start-guard" / "client" / "9-1009-3.json.9.tmp", "half");
    auto a = process(10);
    check(a->skipped().empty() && fs::is_empty(g_root / "start-guard" / "client"), "cut-off marks are dropped, nobody skipped");
    uint64_t t = 0;
    a->begin(mod("held"), &t);
    a->abandon();  // Kiln stops the start itself
    die(a, 10);
    auto b = process(11);
    check(!listed(*b, "held"), "a start Kiln stopped itself blames nobody");
}

void fingerprints() {
    fresh("hash");
    write(g_root / "a", "one");
    write(g_root / "b", "two");
    const auto ab = kiln::start_guard::fingerprint_of({g_root / "a", g_root / "b"});
    check(ab.size() == 16 && ab == kiln::start_guard::fingerprint_of({g_root / "b", g_root / "a"}), "the files' order does not matter");
    write(g_root / "b", "two!");
    check(ab != kiln::start_guard::fingerprint_of({g_root / "a", g_root / "b"}), "a changed byte does");
    check(kiln::start_guard::fingerprint_of({g_root / "missing"}).empty(), "a file that cannot be read has none");
}

}  // namespace

int main() {
    idle();
    crash_then_skip();
    changed_file();
    try_again();
    removed_by_hand();
    two_processes();
    reused_pid();
    nested_and_threads();
    hosts();
    disk_refuses();
    power_cut_and_abandon();
    fingerprints();
    std::printf("%d failure(s)\n", failures);
    return failures ? 1 : 0;
}
