// SPDX-License-Identifier: MIT
// Host tests of the crash guard's rules (src/start_guard_model.h): a start the game crashed in is skipped at the next one;
// a start that was only cut off is tried once more first; and only that one. A "process" here is a Guard object with its
// own pid; it "dies" when the test drops it without end() and takes its pid out of the live set, and it "crashes" when it
// leaves a crash note too. No Wine or game.
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <memory>
#include <set>
#include <string>
#include <vector>

#include "start_guard_model.h"

namespace fs = std::filesystem;
using kiln::start_guard::CrashNote;
using kiln::start_guard::Env;
using kiln::start_guard::Guard;
using kiln::start_guard::Skipped;
using kiln::start_guard::Subject;
using kiln::start_guard::Why;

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
std::string g_world;                 // what a world would lose ("": nothing)
std::vector<std::string> g_asked;    // the ids it was asked about

fs::path dir(const std::string& side = "client") { return g_root / "start-guard" / side; }

void write(const fs::path& file, const std::string& text) {
    fs::create_directories(file.parent_path());
    std::ofstream(file, std::ios::binary) << text;
}
std::string read(const fs::path& file) {
    std::ifstream in(file, std::ios::binary);
    return std::string(std::istreambuf_iterator<char>(in), {});
}

std::unique_ptr<Guard> process(uint32_t pid, const std::string& side = "client") {
    g_live.insert(pid);
    Env env;
    env.dir = dir(side);
    env.pid = pid;
    env.started = 1000 + pid;
    env.alive = [](uint32_t p, uint64_t started) { return g_live.count(p) && (!started || started == 1000 + p); };
    env.thread = [] { return g_thread; };
    env.now = [] { return std::string("2026-12-25T12:00:00Z"); };
    env.arm = [](const fs::path& file) { std::ofstream(file, std::ios::binary).flush(); };  // no folder: no note, as in the game
    env.kept_by = [](const std::string&, const std::vector<std::string>& ids) {
        g_asked = ids;
        return g_world;
    };
    env.log = [](bool, const std::string& text) { g_log += text + "\n"; };
    auto g = std::make_unique<Guard>(std::move(env));
    g->sweep();
    return g;
}

// ended, closed or crashed without a trace
void die(std::unique_ptr<Guard>& g, uint32_t pid) {
    g.reset();
    g_live.erase(pid);
}
// crashed, and Kiln saw it (thread: the one that crashed)
void crash(std::unique_ptr<Guard>& g, uint32_t pid, uint32_t thread = 1, const std::string& side = "client") {
    CrashNote note{CrashNote::kMagic, 0xC0000005u, thread};
    std::string bytes(sizeof note, '\0');
    std::memcpy(bytes.data(), &note, sizeof note);
    write(dir(side) / (std::to_string(pid) + "-" + std::to_string(1000 + pid) + ".crash"), bytes);
    die(g, pid);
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

// The mod's start, all of it: why it did not start, or None.
Why whole(Guard& g, const Subject& s) {
    uint64_t ticket = 0;
    const Why why = g.begin(s, &ticket);
    if (why == Why::None) g.end(ticket);
    return why;
}
bool starts(Guard& g, const Subject& s) { return whole(g, s) == Why::None; }

const Skipped* in(const std::vector<Skipped>& list, const std::string& id) {
    for (const auto& s : list)
        if (s.id == id) return &s;
    return nullptr;
}
bool listed(Guard& g, const std::string& id) { return in(g.skipped(), id) != nullptr; }
bool watched(Guard& g, const std::string& id) { return in(g.watched(), id) != nullptr; }
bool said(const std::string& text) { return g_log.find(text) != std::string::npos; }

void fresh(const char* name) {
    g_root = fs::temp_directory_path() / ("kiln-start-guard-test-" + std::string(name));
    fs::remove_all(g_root);
    fs::create_directories(g_root);
    g_live.clear();
    g_log.clear();
    g_world.clear();
    g_asked.clear();
    g_thread = 1;
}

// a game without mods: the guard reads and leaves the disk as it was
void idle() {
    fresh("idle");
    auto a = process(10);
    check(a->skipped().empty() && a->watched().empty(), "nothing is skipped on a fresh install");
    check(fs::is_empty(g_root), "with no mod to start, nothing is written");
}

// Kiln saw the crash: skipped at the next start already
void crash_then_skip() {
    fresh("crash");
    auto a = process(10);
    uint64_t t = 0;
    check(a->begin(mod("boom"), &t) == Why::None && t != 0, "a first start is written down");
    check(fs::exists(dir() / "10-1010.crash"), "and the crash note is ready before it");
    crash(a, 10);
    auto b = process(11);
    check(listed(*b, "boom") && !watched(*b, "boom"), "the next start lists the mod the game crashed in");
    check(said("skipped, the game crashed while it was starting"), "and says so");
    check(whole(*b, mod("boom")) == Why::Crashed, "it is skipped, for a crash");
    check(starts(*b, mod("other")), "other mods start");
    check(!fs::exists(dir() / "10-1010.crash") && !fs::exists(dir() / "10-1010-1.json"), "the read notes are gone");
    die(b, 11);
    auto c = process(12);
    check(whole(*c, mod("boom")) == Why::Crashed, "and stays skipped at later starts");
    check(!listed(*c, "other") && !watched(*c, "other"), "a start that returned left nothing");
}

// no evidence of a crash (closed, ended, power cut): tried once more; skipped only when that start is cut off too
void cut_off_twice() {
    fresh("cutoff");
    auto a = process(10);
    uint64_t t = 0;
    a->begin(mod("slow"), &t);
    die(a, 10);
    auto b = process(11);
    check(!listed(*b, "slow") && watched(*b, "slow"), "a start that was only cut off is watched, not skipped");
    check(said("its start was cut off") && !said("skipped, the game crashed"), "and the log says which it was");
    check(b->begin(mod("slow"), &t) == Why::None && t != 0, "it is started again");
    die(b, 11);
    auto c = process(12);
    check(listed(*c, "slow") && !watched(*c, "slow"), "cut off a second time: skipped");
    check(whole(*c, mod("slow")) == Why::CutOff, "with the words for it");
    check(said("skipped, its start was cut off twice"), "in the log too");
    die(c, 12);
    auto d = process(13);
    check(whole(*d, mod("slow")) == Why::CutOff, "the reason lasts");

    fresh("cutoff-fine");
    a = process(10);
    a->begin(mod("slow"), &t);
    die(a, 10);
    b = process(11);
    check(starts(*b, mod("slow")) && watched(*b, "slow"), "a start that goes through");
    die(b, 11);
    c = process(12);
    check(!listed(*c, "slow") && !watched(*c, "slow"), "ends the watch");
    c->begin(mod("slow"), &t);
    die(c, 12);
    d = process(13);
    check(!listed(*d, "slow") && watched(*d, "slow"), "so a later cut-off counts as the first again");

    fresh("cutoff-crash");
    a = process(10);
    a->begin(mod("slow"), &t);
    die(a, 10);
    b = process(11);
    b->begin(mod("slow"), &t);
    crash(b, 11);
    c = process(12);
    check(whole(*c, mod("slow")) == Why::Crashed, "a crash at the second try is called a crash");

    fresh("cutoff-changed");
    a = process(10);
    a->begin(mod("slow"), &t);
    die(a, 10);
    b = process(11);
    write(g_root / "slow.dll", "second version of slow");
    b->begin(mod("slow"), &t);
    check(!watched(*b, "slow"), "a changed file ends the watch");
    die(b, 11);
    c = process(12);
    check(!listed(*c, "slow") && watched(*c, "slow"), "and the new file has its own two tries");
}

// an empty or half crash note is no evidence
void crash_notes() {
    fresh("note");
    auto a = process(10);
    uint64_t t = 0;
    a->begin(mod("slow"), &t);
    write(dir() / "10-1010.crash", "KCH");
    die(a, 10);
    auto b = process(11);
    check(!listed(*b, "slow") && watched(*b, "slow"), "a half written crash note is no crash");

    fresh("note-later");
    a = process(10);
    check(starts(*a, mod("fine")), "a mod starts");
    crash(a, 10);
    b = process(11);
    check(!listed(*b, "fine") && !watched(*b, "fine"), "a crash after the starts blames none of them");

    fresh("note-running");
    a = process(10);
    a->begin(mod("slow"), &t);
    b = process(11);
    check(fs::exists(dir() / "10-1010.crash"), "the crash note of a running process is left alone");
}

void changed_file() {
    fresh("changed");
    auto a = process(10);
    uint64_t t = 0;
    a->begin(mod("boom"), &t);
    crash(a, 10);
    write(g_root / "boom.dll", "second version of boom");  // changed before the next start looked
    auto b = process(11);
    check(listed(*b, "boom"), "the list holds the version that was starting");
    check(starts(*b, mod("boom")), "a changed file is tried again");
    check(!listed(*b, "boom") && said("its file changed"), "and leaves the list");
}

void removed_file() {
    fresh("removed");
    auto a = process(10);
    uint64_t t = 0, u = 0;
    a->begin(mod("boom"), &t);
    g_thread = 2;
    a->begin(mod("slow"), &u);
    g_thread = 1;
    crash(a, 10, 1);
    auto b = process(11);
    check(listed(*b, "boom"), "a crashed mod is listed while its file is there");
    die(b, 11);
    fs::remove(g_root / "boom.dll");
    auto c = process(12);
    check(!listed(*c, "boom") && said("not there any more"), "a removed mod leaves the list");

    fresh("removed-watched");
    a = process(10);
    a->begin(mod("slow"), &t);
    die(a, 10);
    fs::remove(g_root / "slow.dll");
    b = process(11);
    check(!watched(*b, "slow") && !fs::exists(dir() / "skipped.json"), "a removed mod is not watched either");
}

void try_again() {
    fresh("retry");
    auto a = process(10);
    uint64_t t = 0;
    a->begin(mod("boom"), &t);
    crash(a, 10);
    auto b = process(11);
    check(b->clear("native", "boom"), "Try again takes it off the list");
    check(!b->clear("native", "boom"), "once");
    check(starts(*b, mod("boom")), "and it starts");
    die(b, 11);
    auto c = process(12);
    check(!listed(*c, "boom") && !watched(*c, "boom"), "for good");

    fresh("retry-watched");
    a = process(10);
    a->begin(mod("slow"), &t);
    die(a, 10);
    b = process(11);
    check(!b->clear("native", "slow") && !watched(*b, "slow"), "Try again on a watched mod ends the watch; it was not skipped");
}

void removed_by_hand() {
    fresh("byhand");
    auto a = process(10);
    uint64_t t = 0;
    a->begin(mod("boom"), &t);
    crash(a, 10);
    auto b = process(11);
    fs::remove(dir() / "skipped.json");
    check(starts(*b, mod("boom")), "deleting skipped.json is Try again for every mod");
}

// skipping it would cost a world something: it is started all the same, and the list says why
void kept_by_a_world() {
    fresh("kept");
    auto a = process(10);
    uint64_t t = 0;
    Subject forge = mod("forge");
    forge.needed_by = {"hammers"};
    a->begin(forge, &t);
    crash(a, 10);
    g_world = "3ad85aea: Big Forge";
    auto b = process(11);
    check(b->begin(forge, &t) == Why::None && t != 0, "a mod whose things a world would lose is started all the same");
    check(g_asked == std::vector<std::string>({"forge", "hammers"}), "the mods that need it are asked about too");
    const auto list = b->watched();
    const Skipped* kept = in(list, "forge");
    check(kept && kept->kept_by == g_world && kept->why == Why::Crashed && !listed(*b, "forge"), "and is listed with the world");
    check(said("because a world could lose things of it (3ad85aea: Big Forge)"), "the log says why");
    crash(b, 11);
    g_world.clear();  // the player took the things out, or went to another world
    auto c = process(12);
    check(whole(*c, forge) == Why::Crashed, "once no world would lose anything, it is skipped");

    fresh("kept-fine");
    a = process(10);
    a->begin(forge = mod("forge"), &t);
    crash(a, 10);
    g_world = "3ad85aea: Big Forge";
    b = process(11);
    check(starts(*b, forge), "started all the same, and this time it goes through");
    die(b, 11);
    c = process(12);
    check(!listed(*c, "forge") && !watched(*c, "forge"), "so it is off both lists");
}

void two_processes() {
    fresh("two");
    auto a = process(10);
    uint64_t t = 0;
    a->begin(mod("slow"), &t);
    auto b = process(11);
    check(!watched(*b, "slow") && starts(*b, mod("slow")), "a start still running in another process is not read");
    crash(a, 10);
    auto server = process(12, "server");
    check(!listed(*server, "slow"), "the server never reads the client's");
    auto c = process(13);
    check(listed(*c, "slow"), "once that process is gone, its own side does");

    // two servers that start together both read the same mark: that is one cut-off, not two
    fresh("two-read");
    a = process(10);
    a->begin(mod("slow"), &t);
    die(a, 10);
    const std::string mark = read(dir() / "10-1010-1.json");
    b = process(11);
    write(dir() / "10-1010-1.json", mark);  // the second one listed the folder before the first removed it
    c = process(12);
    check(!listed(*c, "slow") && watched(*c, "slow"), "one mark read by two processes counts once");

    // a temporary file of a process that is writing it now
    fresh("two-write");
    g_live = {30};
    write(dir() / "skipped.json.30.tmp", "half");
    write(dir() / "skipped.json.31.tmp", "half");
    a = process(10);
    check(fs::exists(dir() / "skipped.json.30.tmp"), "a file another process is writing is left alone");
    check(!fs::exists(dir() / "skipped.json.31.tmp"), "one of a process that is gone is not");
}

void reused_pid() {
    fresh("pid");
    auto a = process(10);
    uint64_t t = 0;
    a->begin(mod("slow"), &t);
    a.reset();  // gone; another process gets pid 10 (same pid, another start time)
    g_live = {10};
    Env env;
    env.dir = dir();
    env.pid = 11;
    env.started = 77;
    env.alive = [](uint32_t p, uint64_t started) { return p == 10 && started == 555; };
    env.thread = [] { return 1u; };
    env.now = [] { return std::string("x"); };
    env.log = [](bool, const std::string&) {};
    Guard b(std::move(env));  // without arm and kept_by
    b.sweep();
    check(watched(b, "slow"), "a used-again pid does not keep a dead start alive");
    check(starts(b, mod("slow")), "a guard without the two optional calls works");
}

void nested_and_threads() {
    fresh("nested");
    auto a = process(10);
    uint64_t outer = 0, inner = 0, other = 0;
    a->begin(mod("loader"), &outer);
    a->begin(mod("child"), &inner);
    g_thread = 2;
    a->begin(mod("beside"), &other);
    crash(a, 10, 1);
    auto b = process(11);
    check(listed(*b, "child") && !listed(*b, "loader"), "on one thread only the innermost start is blamed");
    check(!listed(*b, "beside") && !watched(*b, "beside"), "a crash on the thread of one start is not the other's");

    fresh("threads");
    a = process(10);
    a->begin(mod("one"), &outer);
    g_thread = 2;
    a->begin(mod("two"), &other);
    crash(a, 10, 77);
    b = process(11);
    check(listed(*b, "one") && listed(*b, "two"), "a crash on a thread of its own: both starts that were running");

    fresh("threads-cut");
    a = process(10);
    a->begin(mod("one"), &outer);
    g_thread = 2;
    a->begin(mod("two"), &other);
    die(a, 10);
    b = process(11);
    check(watched(*b, "one") && watched(*b, "two"), "cut off without a trace: both are watched");
}

void hosts() {
    fresh("host-silent");
    auto a = process(10);
    uint64_t t = 0;
    a->begin(mod("host", true), &t);
    crash(a, 10);
    auto b = process(11);
    check(!listed(*b, "host") && starts(*b, mod("host", true)), "a host that wrote no start down is not skipped");
    check(said("so it is not skipped"), "and the log says why");

    fresh("host-reporting");
    a = process(10);
    uint64_t host = 0, child = 0;
    a->begin(mod("host", true), &host);
    a->begin(mod("child"), &child);
    a->end(child);
    crash(a, 10);
    b = process(11);
    check(listed(*b, "host") && !listed(*b, "child"), "a host that writes its mods' starts down is blamed for its own crash");

    fresh("host-child");
    a = process(10);
    a->begin(mod("host", true), &host);
    a->begin(mod("child"), &child);
    crash(a, 10);
    b = process(11);
    check(!listed(*b, "host") && listed(*b, "child"), "and a crash in a mod it starts is that mod's");
}

void disk_refuses() {
    fresh("full");
    write(g_root / "start-guard", "a file where the folder should be");
    auto a = process(10);
    uint64_t t = 7;
    check(a->begin(mod("fine"), &t) == Why::None && t == 0, "a disk that takes no mark: the mod starts, nothing written down");
    a->end(t);

    fresh("list");
    auto b = process(20);
    b->begin(mod("boom"), &t);
    crash(b, 20);
    fs::create_directories(dir() / "skipped.json" / "x");  // the list cannot be written
    auto c = process(21);
    check(!starts(*c, mod("boom")), "the list cannot be written: skipped from memory this start");
    check(c->clear("native", "boom") && starts(*c, mod("boom")), "and Try again works from memory too");
    die(c, 21);
    fs::remove_all(dir() / "skipped.json");
    auto d = process(22);
    check(whole(*d, mod("boom")) == Why::Crashed, "the marks were kept, so the next start skips it too");
}

void power_cut_and_abandon() {
    fresh("cut");
    write(dir() / "9-1009-1.json", "{\"kind\":\"nat");
    write(dir() / "9-1009-2.json", "");
    write(dir() / "9-1009-3.json.9.tmp", "half");
    write(dir() / "9-1009.crash", "");
    auto a = process(10);
    check(a->skipped().empty() && a->watched().empty() && fs::is_empty(dir()), "cut-off marks are dropped, nobody skipped");
    uint64_t t = 0;
    a->begin(mod("held"), &t);
    a->abandon();  // Kiln stops the start itself
    die(a, 10);
    auto b = process(11);
    check(!listed(*b, "held") && !watched(*b, "held"), "a start Kiln stopped itself blames nobody");
}

// a list of an odd make (an older or newer Kiln, or edited by hand) and a name that is no UTF-8
void odd_input() {
    fresh("odd");
    write(dir() / "skipped.json",
          R"({"format":1,"mods":[{"kind":"native","id":"old","name":"old"},7,{"kind":"","id":"x"}],"watched":"no"})");
    auto a = process(10);
    check(a->skipped().size() == 1 && whole(*a, mod("old")) == Why::Crashed, "an entry without a reason or a file is still skipped");
    Subject s = mod("name");
    s.name = "caf\xE9";
    uint64_t t = 0;
    check(a->begin(s, &t) == Why::None && t != 0, "a name that is no UTF-8 is written down all the same");
    crash(a, 10);
    auto b = process(11);
    check(listed(*b, "name"), "and read back");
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
    cut_off_twice();
    crash_notes();
    changed_file();
    removed_file();
    try_again();
    removed_by_hand();
    kept_by_a_world();
    two_processes();
    reused_pid();
    nested_and_threads();
    hosts();
    disk_refuses();
    power_cut_and_abandon();
    odd_input();
    fingerprints();
    std::printf("%d failure(s)\n", failures);
    return failures ? 1 : 0;
}
