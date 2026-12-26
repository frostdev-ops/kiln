// SPDX-License-Identifier: MIT
// Host unit tests for kiln::mod_inventory (native/core/src/mod_inventory.h).
#include <cassert>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <string>

#include "../src/mod_inventory.h"

namespace fs = std::filesystem;
using namespace kiln::mod_inventory;

static void write_file(const fs::path& p, const std::string& body) {
    fs::create_directories(p.parent_path());
    std::ofstream out(p, std::ios::binary);
    out << body;
}

static const KnownMod* find_by(const std::vector<KnownMod>& list, const std::string& loader, const std::string& id) {
    for (const auto& m : list)
        if (m.loader == loader && detail::mod_matches_id(m, id)) return &m;
    return nullptr;
}

int main(int argc, char** argv) {
    if (argc < 2) {
        std::cerr << "usage: mod_inventory_test <scratch_dir>\n";
        return 2;
    }
    const fs::path root = fs::path(argv[1]);
    fs::remove_all(root);

    // ---- 1. Legacy layout across loaders ----
    {
        const fs::path game = root / "legacy";
        const fs::path kiln = game / "kiln";
        const fs::path state = kiln / "state";

        // Kiln mods: one enabled both, one client-only, one disabled
        write_file(kiln / "mods" / "my-skills" / "kiln.mod.json",
                   R"({"id":"my-skills","name":"My Skills","version":"1.2.0","side":"both"})");
        write_file(kiln / "mods" / "hud-only" / "kiln.mod.json",
                   R"({"id":"hud-only","name":"HUD Only","version":"0.5.0","side":"client"})");
        write_file(kiln / "mods" / "off-mod" / "kiln.mod.json",
                   R"({"id":"off-mod","name":"Off Mod","version":"1.0.0"})");
        write_file(kiln / "mods" / "off-mod" / ".disabled", "");

        // ShroudForge mods: one enabled client+server, one disabled, one client-only, one EML launcher
        write_file(game / "mods" / "SkillTreeExpanded" / "mod.json",
                   R"({"id":"skilltree-expanded","name":"SkillTree Expanded","version":"2.1.0"})");
        write_file(game / "mods" / "SkillTreeExpanded" / "extended.mod.json",
                   R"({"enabled":true,"targets":["client","server"]})");
        write_file(game / "mods" / "SfOff" / "mod.json",
                   R"({"id":"sf-off","name":"SF Off","version":"1.0.0"})");
        write_file(game / "mods" / "SfOff" / "extended.mod.json",
                   R"({"enabled":false,"targets":["client","server"]})");
        write_file(game / "mods" / "SfClientOnly" / "mod.json",
                   R"({"id":"sf-client","version":"0.9.0"})");
        write_file(game / "mods" / "SfClientOnly" / "extended.mod.json",
                   R"({"enabled":true,"targets":["client"]})");
        write_file(game / "mods" / "EmlViaSf" / "mod.json",
                   R"({"id":"eml-mod","name":"EML Mod","version":"3.0.1"})");
        write_file(game / "mods" / "EmlViaSf" / "extended.mod.json",
                   R"({"enabled":true,"launcher":"EML"})");

        // EMF, Flame, Enshwick, Native, Plugin, Greeneye, SET, DLLMod
        write_file(game / "emf" / "mods" / "emf-a" / "mod.json",
                   R"({"id":"emf-a","name":"EMF A","version":"1.1.0"})");
        write_file(game / "mods" / "flame-a" / "flame.json",
                   R"({"id":"flame-a","name":"Flame A","version":"0.4.0"})");
        write_file(game / "mods" / "enshwick-a" / "pack.toml",
                   "id = \"enshwick-a\"\nname = \"Enshwick A\"\nversion = \"1.0.0\"\nside = \"server\"\n");
        write_file(kiln / "native" / "nat-a" / "native.json",
                   R"({"id":"nat-a","name":"Nat A","version":"0.2.0","side":"both"})");
        write_file(kiln / "plugins" / "custom-plug.dll", "stub");
        write_file(kiln / "plugins" / "kiln-skills.dll", "builtin");
        write_file(game / "greeneye" / "ge-a" / "mod.json", R"({"id":"ge-a","version":"1.0.0"})");
        write_file(game / "shrouded_engine_tweaks" / "mods" / "set-a" / "init.lua", "--");
        write_file(game / "Mods" / "EnshroudedModLoader" / "dll-a" / "mod.json", R"({"id":"dll-a","version":"0.1.0"})");

        Inputs in;
        in.profile_mode = KILN_PROFILE_LEGACY;
        in.side = KILN_SIDE_SERVER;
        in.game_dir = game;
        in.kiln_dir = kiln;
        in.state_dir = state;
        const auto mods = collect(in);

        const auto* ms = find_by(mods, "kiln", "my-skills");
        assert(ms && ms->installed && ms->enabled && ms->version == "1.2.0" && ms->name == "My Skills");
        const auto* hud = find_by(mods, "kiln", "hud-only");
        assert(hud && hud->installed && !hud->enabled);  // client-only on server
        const auto* off = find_by(mods, "kiln", "off-mod");
        assert(off && off->installed && !off->enabled);

        const auto* ste = find_by(mods, "shroudforge", "skilltree-expanded");
        assert(ste && ste->installed && ste->enabled && ste->version == "2.1.0");
        assert(find_by(mods, "shroudforge", "SkillTreeExpanded") == ste);  // folder alias
        const auto* sfo = find_by(mods, "shroudforge", "sf-off");
        assert(sfo && sfo->installed && !sfo->enabled);
        const auto* sfc = find_by(mods, "shroudforge", "sf-client");
        assert(sfc && sfc->installed && !sfc->enabled);  // client-only on server

        const auto* eml = find_by(mods, "eml", "eml-mod");
        assert(eml && eml->installed && eml->enabled && eml->version == "3.0.1");
        assert(find_by(mods, "shroudforge", "eml-mod") == nullptr);

        assert(find_by(mods, "emf", "emf-a")->enabled);
        assert(find_by(mods, "flame", "flame-a")->enabled);
        assert(find_by(mods, "enshwick", "enshwick-a")->enabled);
        assert(find_by(mods, "native", "nat-a")->enabled);
        assert(find_by(mods, "plugin", "custom-plug")->enabled);
        assert(find_by(mods, "plugin", "kiln-skills") == nullptr);  // built-in excluded
        assert(find_by(mods, "greeneye", "ge-a")->enabled);
        assert(find_by(mods, "set", "set-a")->enabled);
        assert(find_by(mods, "dllmod", "dll-a")->enabled);

        // Client side flips client-only and server-only enshwick
        in.side = KILN_SIDE_CLIENT;
        const auto cmods = collect(in);
        assert(find_by(cmods, "kiln", "hud-only")->enabled);
        assert(find_by(cmods, "shroudforge", "sf-client")->enabled);
        assert(!find_by(cmods, "enshwick", "enshwick-a")->enabled);

        // JSON round-trip
        const std::string j = to_json(mods);
        const auto back = parse_json(j);
        assert(back.size() == mods.size());
        const auto* ste2 = find_by(back, "shroudforge", "skilltree-expanded");
        assert(ste2 && ste2->enabled && ste2->version == "2.1.0" && ste2->name == "SkillTree Expanded");
    }

    // ---- 2. Active profile, shroudforge.json profileOff skipped vs running, custom sf root ----
    {
        const fs::path game = root / "active";
        const fs::path kiln = game / "kiln";
        const fs::path state = kiln / "state";
        const fs::path custom_sf = game / "custom_sf_mods";
        write_file(game / "shroudforge" / "config" / "modloader-config.json",
                   R"({"paths":{"mods":"custom_sf_mods"}})");

        write_file(custom_sf / "SkippedPkg" / "mod.json", R"({"id":"skipped-pkg","version":"1.0.0"})");
        write_file(custom_sf / "SkippedPkg" / "extended.mod.json", R"({"enabled":true,"targets":["client","server"]})");
        write_file(custom_sf / "OwnRunning" / "mod.json", R"({"id":"own-running","version":"1.5.0"})");
        write_file(custom_sf / "OwnRunning" / "extended.mod.json", R"({"enabled":true,"targets":["client","server"]})");

        write_file(state / "shroudforge.json",
                   "{\"pid\":4242,\"profileOff\":["
                   "{\"path\":\"" + detail::utf8(custom_sf / "SkippedPkg") + "\",\"skipped\":true},"
                   "{\"path\":\"" + detail::utf8(custom_sf / "OwnRunning") + "\",\"skipped\":false}"
                   "]}");

        Inputs in;
        in.profile_mode = KILN_PROFILE_ACTIVE;
        in.profile_dropins = 0;
        in.side = KILN_SIDE_CLIENT;
        in.launch_backend = KILN_LAUNCH_BACKEND_HOSTED;
        in.game_dir = game;
        in.kiln_dir = kiln;
        in.state_dir = state;
        in.current_pid = 4242;
        in.profile_entries.push_back({"shroudforge", "skipped-pkg", "1.0.0", detail::utf8(custom_sf / "SkippedPkg"), false});
        in.profile_entries.push_back({"shroudforge", "own-running", "1.5.0", detail::utf8(custom_sf / "OwnRunning"), false});
        const auto mods = collect(in);

        const auto* sk = find_by(mods, "shroudforge", "skipped-pkg");
        assert(sk && sk->installed && !sk->enabled);
        const auto* own = find_by(mods, "shroudforge", "own-running");
        assert(own && own->installed && own->enabled);

        // Kiln backend with real sfi.json format-1 schema (launch.pid, intent/data/lua/skip, phase aside/refused)
        write_file(state / "sfi.json", R"({
            "format": 1,
            "phase": "running",
            "launch": {"pid": 4242},
            "packages": [
                {"id": "skipped-pkg", "intent": "selected", "data": "applied", "lua": "running", "runtimeActive": true, "archivePresent": true, "skip": null},
                {"id": "own-running", "intent": "selected", "data": "excluded", "lua": "not-needed", "runtimeActive": false, "archivePresent": false, "skip": {"code": "failed"}},
                {"id": "disabled-sfi", "intent": "disabled", "data": "not-needed", "lua": "not-needed", "skip": null}
            ]
        })");
        in.launch_backend = KILN_LAUNCH_BACKEND_KILN;
        const auto kmods = collect(in);
        assert(find_by(kmods, "shroudforge", "skipped-pkg")->enabled);
        assert(!find_by(kmods, "shroudforge", "own-running")->enabled);

        // Wrong launch.pid in sfi.json is ignored (falls back to profile entries)
        in.current_pid = 9999;
        const auto wrong_pid = collect(in);
        assert(!find_by(wrong_pid, "shroudforge", "skipped-pkg")->enabled);
        in.current_pid = 4242;

        // sfi.json phase "aside" or "refused" reports no kiln-sfi packages active
        write_file(state / "sfi.json", R"({"format":1,"phase":"refused","launch":{"pid":4242},"packages":[]})");
        const auto refused_sfi = collect(in);
        assert(!find_by(refused_sfi, "shroudforge", "skipped-pkg")->enabled);

        // shroudforge.json mode "off" / "failed" disables all ShroudForge mods in non-kiln-backend starts
        in.launch_backend = KILN_LAUNCH_BACKEND_HOSTED;
        write_file(state / "shroudforge.json", R"({"pid":4242,"mode":"off","profileOff":[]})");
        const auto sf_off_mode = collect(in);
        assert(!find_by(sf_off_mode, "shroudforge", "skipped-pkg")->enabled);
        assert(!find_by(sf_off_mode, "shroudforge", "own-running")->enabled);

        // Before shroudforge.json is written, a profile-off ShroudForge entry stays disabled (not flipped by sf_root scan)
        fs::remove(state / "shroudforge.json");
        const auto pre_sf_state = collect(in);
        assert(!find_by(pre_sf_state, "shroudforge", "skipped-pkg")->enabled);
        assert(!find_by(pre_sf_state, "shroudforge", "own-running")->enabled);

        // NO_MODS forces everything off
        in.profile_mode = KILN_PROFILE_NO_MODS;
        const auto nomods = collect(in);
        for (const auto& m : nomods) assert(!m.enabled);
    }

    fs::remove_all(root);
    std::printf("mod_inventory_test: PASS\n");
    return 0;
}
