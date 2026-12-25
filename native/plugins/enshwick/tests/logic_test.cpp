// SPDX-License-Identifier: MIT
// Unit tests of kiln-enshwick's decisions (src/logic.h), on any machine:
//   c++ -std=c++20 -O1 -o /tmp/logic_test native/plugins/enshwick/tests/logic_test.cpp && /tmp/logic_test
#include "../src/logic.h"
#include "../src/tree.h"

#include <cstdio>
#include <chrono>
#include <map>
#include <thread>

using namespace kenshwick;

static int g_fail = 0, g_ok = 0;
#define CHECK(cond)                                                       \
    do {                                                                  \
        if (cond) ++g_ok;                                                 \
        else ++g_fail, std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
    } while (0)

static const Action* find(const std::vector<Action>& v, const std::string& folder) {
    for (const auto& a : v)
        if (a.folder == folder) return &a;
    return nullptr;
}

int main() {
    // release answers as the loader reads them
    CHECK(release_answer(Hold::Holding) == 1);
    CHECK(release_answer(Hold::Expired) == 2);
    CHECK(release_answer(Hold::None) == 0);
    for (int i = 0; i < 100; ++i) {
        std::atomic<int> hold{static_cast<int>(Hold::Holding)};
        uint32_t released = 0, expired = 0;
        std::thread a([&] { released = release_hold(hold); });
        std::thread b([&] { expired = expire_hold(hold); });
        a.join(); b.join();
        CHECK(released == expired);
        CHECK(release_hold(hold) == (expired == 2 ? 2u : 0u));
    }

    // folder names
    CHECK(safe_folder_name("you.material-stacks"));
    CHECK(safe_folder_name("enshwick.better-altars"));
    CHECK(!safe_folder_name("enshwick"));
    CHECK(!safe_folder_name("EnShWiCk"));
    CHECK(!safe_folder_name(""));
    CHECK(!safe_folder_name(".."));
    CHECK(!safe_folder_name("a/b"));
    CHECK(!safe_folder_name("a\\b"));
    CHECK(!safe_folder_name("c:x"));
    CHECK(!safe_folder_name("trail."));
    CHECK(!safe_folder_name("trail "));
    CHECK(!safe_folder_name(".hidden"));
    CHECK(!safe_folder_name("con"));
    CHECK(!safe_folder_name("NUL.mod"));
    CHECK(safe_folder_name("console.tools"));
    std::string why;
    CHECK(!safe_folder_name("x|y", &why) && !why.empty());

    // forms
    CHECK(classify(true, true, false) == ModForm::Pack);
    CHECK(classify(false, true, false) == ModForm::Luau);
    CHECK(classify(true, false, true) == ModForm::Dll);
    CHECK(classify(false, false, false) == ModForm::Unknown);
    CHECK(std::string(form_name(ModForm::Pack)) == "pack");

    // loader choice
    CHECK(pick_loader("auto", true, true) == LoaderPick::Game);
    CHECK(pick_loader("auto", false, true) == LoaderPick::Bundled);
    CHECK(pick_loader("", false, false) == LoaderPick::None);
    CHECK(pick_loader("Bundled", true, true) == LoaderPick::Bundled);
    CHECK(pick_loader("bundled", true, false) == LoaderPick::None);
    CHECK(pick_loader("game", false, true) == LoaderPick::None);

    // the bundled loader's tag file (tag, then commit): the new name first, the old name for older bundles and hand
    // uploads, "" with neither
    {
        const std::wstring tag_name = kTagFile, old_name = kOldTagFile;
        CHECK(tag_name.find(L"version") == std::wstring::npos);  // FTP hosts that refuse "*version.txt" (G-Portal)
        CHECK(tag_name != old_name);
        std::map<std::wstring, std::string> files;
        std::vector<std::wstring> asked;
        auto read = [&](const wchar_t* name, std::string* text) {
            asked.push_back(name);
            const auto it = files.find(name);
            if (it == files.end()) return false;
            *text = it->second;
            return true;
        };
        CHECK(read_loader_tag(read).empty());  // neither
        CHECK(asked == (std::vector<std::wstring>{tag_name, old_name}));
        files[old_name] = "v1.0.0-alpha.13\r\n0123abcd\r\n";  // old name only; a text-mode FTP upload's CRLF
        CHECK(read_loader_tag(read) == "v1.0.0-alpha.13");
        files[tag_name] = "v1.0.0\n196831b6\n";  // both: the new name wins, the old one is not read
        asked.clear();
        CHECK(read_loader_tag(read) == "v1.0.0");
        CHECK(asked == std::vector<std::wstring>{tag_name});
        files.erase(old_name);  // new name only
        CHECK(read_loader_tag(read) == "v1.0.0");
        files[tag_name] = "v1.0.0-alpha.15";  // no line end
        CHECK(read_loader_tag(read) == "v1.0.0-alpha.15");
        files[tag_name] = "";  // an empty new file is read as it is: no tag, never the old file's
        files[old_name] = "v1.0.0-alpha.13\n";
        CHECK(read_loader_tag(read).empty());
    }

    // the version the loader names when it starts, and whether it is older than another
    CHECK(started_version("00:14:43.077Z info  [enshwick] Enshwick 1.0.0-alpha.14 starting on Wine 9.0, 16 logical processors") == "1.0.0-alpha.14");
    CHECK(started_version("00:13:54.476Z info  [enshwick] Enshwick 1.0.0 (ABI 1.0) starting on Windows 11, 16 logical processors") == "1.0.0");
    CHECK(started_version("info [enshwick] Enshwick fake starting on Wine").empty());
    CHECK(started_version("info [enshwick] starting on Wine").empty() && started_version("Enshwick starting on Wine").empty());
    CHECK(started_version("info [enshwick] Enshwick 1.0.0 is ready").empty() && started_version("").empty());
    CHECK(older_version("1.0.0-alpha.14", "v1.0.0") && !older_version("v1.0.0", "1.0.0-alpha.14"));
    CHECK(older_version("1.0.0-alpha.9", "1.0.0-alpha.14") && !older_version("1.0.0-alpha.14", "1.0.0-alpha.9"));
    CHECK(older_version("1.0.0-alpha.17", "1.0.0-beta.1") && older_version("1.0.0-alpha", "1.0.0-alpha.1"));
    CHECK(older_version("1.0.0", "1.0.1") && older_version("1.9.0", "1.10.0") && !older_version("2.0.0", "1.10.3"));
    CHECK(!older_version("1.0.0", "v1.0.0") && !older_version("1.0.0-alpha.14", "1.0.0-alpha.14") && !older_version("1.0.0+a", "1.0.0"));
    CHECK(!older_version("", "v1.0.0") && !older_version("1.0.0", "") && !older_version("main", "v1.0.0") && !older_version("1.0", "1.0.1"));
    CHECK(older_own_loader_note("1.0.0-alpha.14", "v1.0.0", true).find("and Enshwick's powrprof.dll so that") != std::string::npos);
    CHECK(older_own_loader_note("1.0.0-alpha.14", "v1.0.0", false).find("powrprof.dll") == std::string::npos);
    CHECK(older_own_loader_note("1.0.0-alpha.14", "v1.0.0", false).find("DLL mods built for an alpha") != std::string::npos);
    CHECK(older_own_loader_note("1.0.0", "v1.1.0", false).find("alpha") == std::string::npos);

    // step aside
    CHECK(step_aside_reason({}).empty());
    StepAsideFacts f;
    f.stub_loaded = true;
    CHECK(step_aside_reason(f).find("powrprof.dll") != std::string::npos);
    f = {};
    f.stub_claimed = true;
    CHECK(!step_aside_reason(f).empty());
    f = {};
    f.loader_loaded = true;
    CHECK(!step_aside_reason(f).empty());
    f = {};
    f.claim_failed = true;
    CHECK(!step_aside_reason(f).empty());

    // marker round trip
    std::string s, fp;
    CHECK(parse_marker(marker_text("C:\\lib\\a b", "00ff"), &s, &fp) && s == "C:\\lib\\a b" && fp == "00ff");
    CHECK(parse_marker("source=x\r\nfingerprint=y\r\n", &s, &fp) && s == "x" && fp == "y");
    CHECK(!parse_marker("source=x\n", &s, &fp));
    CHECK(!parse_marker("", &s, &fp));

    // fingerprint: order-independent, sensitive to size/time/name, case-folded names
    const std::string a = fingerprint({{"pack.toml", 10, 5}, {"items.toml", 3, 1}});
    CHECK(a == fingerprint({{"items.toml", 3, 1}, {"pack.toml", 10, 5}}));
    CHECK(a != fingerprint({{"items.toml", 3, 1}, {"pack.toml", 11, 5}}));
    CHECK(a != fingerprint({{"items.toml", 3, 1}, {"pack.toml", 10, 6}}));
    CHECK(a != fingerprint({{"items.toml", 3, 1}}));
    CHECK(a.size() == 16);

    // sync plan
    std::vector<Wanted> wanted = {{"you.a", "L/a", "1"}, {"you.b", "L/b", "2"}, {"you.c", "L/c", "3"},
                                  {"you.hand", "L/h", "4"}, {"You.A", "L/a2", "9"}};
    std::vector<Existing> existing = {{"you.b", true, "L/b", "2"},       // unchanged copy
                                      {"YOU.C", true, "L/c", "old"},     // changed source
                                      {"you.hand", false, "", ""},       // player's own
                                      {"you.gone", true, "L/g", "5"},    // no longer listed
                                      {"player.mod", false, "", ""}};    // player's, untouched
    const auto plan = plan_sync(wanted, existing);
    CHECK(find(plan, "you.a") && find(plan, "you.a")->act == Act::Copy);
    CHECK(find(plan, "you.b") && find(plan, "you.b")->act == Act::Keep);
    CHECK(find(plan, "you.c") && find(plan, "you.c")->act == Act::Refresh);
    CHECK(find(plan, "you.hand") && find(plan, "you.hand")->act == Act::Conflict);
    CHECK(find(plan, "You.A") && find(plan, "You.A")->act == Act::Conflict);
    CHECK(find(plan, "you.gone") && find(plan, "you.gone")->act == Act::Remove);
    CHECK(!find(plan, "player.mod"));
    CHECK(plan_sync({}, {{"x", false, "", ""}}).empty());
    // a managed folder the profile lists again under another case stays (no remove + copy)
    const auto again = plan_sync({{"Mod.X", "L/x", "1"}}, {{"mod.x", true, "L/x", "1"}});
    CHECK(again.size() == 1 && again[0].act == Act::Keep);

    // log mirroring
    CHECK(worth_mirroring("2026-11-07 INFO enshwick: Enshwick 1.0.0 starting on Wine 10.0"));
    // the loader's start export: the current one first, the alpha one for an older copy, none for another DLL
    const auto only = [](std::initializer_list<std::string_view> have) {
        return [have](const char* name) { return std::find(have.begin(), have.end(), std::string_view(name)) != have.end(); };
    };
    CHECK(std::string_view(start_export_of(only({"enshwick_start_v3"}))) == "enshwick_start_v3");
    CHECK(std::string_view(start_export_of(only({"enshwick_start"}))) == "enshwick_start");
    CHECK(std::string_view(start_export_of(only({"enshwick_start", "enshwick_start_v3"}))) == "enshwick_start_v3");
    CHECK(start_export_of(only({"DllMain"})) == nullptr && start_export_of(only({})) == nullptr);
    CHECK(worth_mirroring("INFO enshwick: ready: 2 of 2 mods running"));
    CHECK(worth_mirroring("INFO enshwick: you.welcome 1.0.0 initialised"));
    CHECK(!worth_mirroring("20:35:26.260Z debug [enshwick] page 0x1000 sealed"));
    CHECK(worth_mirroring("20:35:26.260Z error [enshwick] game build f075/1 reflects no types"));
    CHECK(worth_mirroring("20:35:26.260Z warn  [you.a] something"));
    size_t off = 0;
    auto l1 = new_lines("a\nb\r\nc", &off);
    CHECK(l1.size() == 2 && l1[0] == "a" && l1[1] == "b" && off == 5);
    auto l2 = new_lines("a\nb\r\nc\n", &off);
    CHECK(l2.size() == 1 && l2[0] == "c" && off == 7);

    CHECK(runs("copy") && runs("keep") && runs("run") && runs("in-place") && runs("refresh"));
    CHECK(!runs("off") && !runs("remove") && !runs("conflict") && !runs("failed") && !runs("missing"));
    CHECK(should_start(1, false) && should_start(0, true) && !should_start(0, false));
    CHECK(!resolution_seen("entries found\n", "entries found\n"));
    CHECK(resolution_seen("old\nentries found\n", "old\n"));
    CHECK(resolution_seen("entries found\n", "a previous longer log\n"));
    CHECK(!resolution_seen("still scanning", "old log"));

    // The actual source snapshot/copy code: links rejected, ancestors free, content/empty-directory edits noticed,
    // errors fail closed, and a copy never clears an existing stage or overwrites a file in it.
    const fs::path base = fs::temp_directory_path() / ("kiln-enshwick-logic-" +
        std::to_string(std::chrono::steady_clock::now().time_since_epoch().count()));
    fs::create_directories(base / "source/sub");
    std::ofstream(base / "source/pack.toml") << "a";
    std::ofstream(base / "source/sub/items.toml") << "b";
    auto check = [](const fs::path&, const fs::path& p, bool regular) {
        std::error_code ec;
        const auto s = fs::symlink_status(p, ec);
        return !ec && !fs::is_symlink(s) && (regular ? fs::is_regular_file(s) : fs::is_directory(s));
    };
    Tree tree;
    CHECK(scan_tree(base / "source", &tree, check));
    CHECK(tree.files.size() == 2 && tree.dirs.size() == 1);
    const auto stamp = tree.stamp;
    auto old_time = fs::last_write_time(base / "source/pack.toml");
    std::ofstream(base / "source/pack.toml") << "z";
    fs::last_write_time(base / "source/pack.toml", old_time);
    CHECK(scan_tree(base / "source", &tree, check) && tree.stamp != stamp);
    const auto edited = tree.stamp;
    fs::create_directory(base / "source/empty");
    CHECK(scan_tree(base / "source", &tree, check) && tree.stamp != edited);
    CHECK(!scan_tree(base / "missing", &tree, check));
    CHECK(!safe_source_path(base / "source/../elsewhere"));
    CHECK(!safe_source_path(base / "source/file:stream"));
    fs::create_directory_symlink(base / "source", base / "linked");
    CHECK(!scan_tree(base / "linked", &tree, check));
    CHECK(scan_tree(base / "linked/sub", &tree, check)); // ancestor above root is allowed
    fs::create_symlink(base / "source/pack.toml", base / "source/file-link");
    CHECK(!scan_tree(base / "source", &tree, check));
    fs::remove(base / "source/file-link");
    fs::create_directory_symlink(base / "source/sub", base / "source/dir-link");
    CHECK(!scan_tree(base / "source", &tree, check));
    fs::remove(base / "source/dir-link");
    CHECK(scan_tree(base / "source", &tree, check));
    fs::create_directory(base / "stage");
    CHECK(copy_tree_files(base / "source", base / "stage", tree));
    std::ofstream(base / "stage/player.txt") << "preserve";
    CHECK(!copy_tree_files(base / "source", base / "stage", tree));
    CHECK(fs::exists(base / "stage/player.txt"));
    fs::remove_all(base);

    std::printf("logic_test: %d ok, %d failed\n", g_ok, g_fail);
    return g_fail ? 1 : 0;
}
