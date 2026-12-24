// SPDX-License-Identifier: MIT
// Host unit tests for kiln::skills::conditions (native/services/skills/file_conditions.h).
#include <cassert>
#include <cstdio>
#include <string>
#include <vector>

#include "file_conditions.h"

using namespace kiln::skills::conditions;
using nlohmann::json;

int main() {
    const std::string known_json = R"([
        {"id":"skilltree-expanded","loader":"shroudforge","name":"SkillTree Expanded","version":"2.1.0","installed":true,"enabled":true,"aliases":["SkillTreeExpanded"]},
        {"id":"disabled-sf","loader":"shroudforge","name":"Disabled SF","version":"1.0.0","installed":true,"enabled":false},
        {"id":"companion","loader":"kiln","name":"Companion","version":"1.4.2","installed":true,"enabled":true},
        {"id":"eml-tweaks","loader":"eml","name":"EML Tweaks","version":"0.9.0","installed":true,"enabled":true}
    ])";
    const auto mods = parse_known_mods(known_json);
    assert(mods.size() == 4);

    // 1. No conditions -> always matches, had_conditions = false
    {
        const auto r = evaluate(json::parse(R"({"gameTree":{"nodes":[]}})"), mods, true);
        assert(r.valid && r.matched && !r.had_conditions);
    }

    // 2. ShroudForge shorthand (mikkel's exact example from #389)
    {
        const auto r = evaluate(json::parse(R"({"when":{"shroudforgeMod":"skilltree-expanded"}})"), mods, true);
        assert(r.valid && r.matched && r.had_conditions);
        assert(r.summary.find("shroudforge:skilltree-expanded") != std::string::npos);

        const auto r_alias = evaluate(json::parse(R"({"when":{"shroudforgeMod":"SkillTreeExpanded"}})"), mods, false);
        assert(r.valid && r_alias.matched);

        const auto r_off = evaluate(json::parse(R"({"when":{"shroudforgeMod":"disabled-sf"}})"), mods, true);
        assert(r_off.valid && !r_off.matched);
        assert(r_off.summary.find("not enabled") != std::string::npos);

        // installed: true matches a disabled mod
        const auto r_inst = evaluate(json::parse(R"({"when":{"shroudforgeMod":"disabled-sf","installed":true}})"), mods, true);
        assert(r_inst.valid && r_inst.matched);
    }

    // 3. General form: mod, loader, version range, prefix form
    {
        const auto r1 = evaluate(json::parse(R"({"when":{"mod":"skilltree-expanded","loader":"shroudforge","version":"^2.0.0"}})"), mods, true);
        assert(r1.valid && r1.matched);

        const auto r2 = evaluate(json::parse(R"({"when":{"mod":"shroudforge:skilltree-expanded","version":">=3.0"}})"), mods, true);
        assert(r2.valid && !r2.matched);
        assert(r2.summary.find("2.1.0") != std::string::npos);

        // Any-loader match
        const auto r3 = evaluate(json::parse(R"({"when":{"mod":"companion","version":">=1.4 <2.0"}})"), mods, true);
        assert(r3.valid && r3.matched);

        // Wrong loader does not match
        const auto r4 = evaluate(json::parse(R"({"when":{"mod":"companion","loader":"eml"}})"), mods, true);
        assert(r4.valid && !r4.matched);

        // EML mod
        const auto r5 = evaluate(json::parse(R"({"when":{"emlMod":"eml-tweaks","version":">=0.9"}})"), mods, false);
        assert(r5.valid && r5.matched);
    }

    // 4. unless + array of conditions + side
    {
        const auto r1 = evaluate(json::parse(R"({"unless":{"shroudforgeMod":"skilltree-expanded"}})"), mods, true);
        assert(r1.valid && !r1.matched);
        assert(r1.summary.find("unless matched") != std::string::npos);

        const auto r2 = evaluate(json::parse(R"({"unless":{"shroudforgeMod":"missing-mod"}})"), mods, true);
        assert(r2.valid && r2.matched);

        const auto r3 = evaluate(json::parse(R"({"when":[{"mod":"companion"},{"side":"server"}],"unless":[{"mod":"disabled-sf"}]})"), mods, true);
        assert(r3.valid && r3.matched);

        const auto r4 = evaluate(json::parse(R"({"when":[{"mod":"companion"},{"side":"server"}]})"), mods, false);
        assert(r4.valid && !r4.matched);
    }

    // 5. Invalid conditions fail closed
    {
        const auto r1 = evaluate(json::parse(R"({"when":123})"), mods, true);
        assert(!r1.valid && !r1.matched);

        const auto r2 = evaluate(json::parse(R"({"when":{"mod":"companion","version":"not-a-range!!!"}})"), mods, true);
        assert(!r2.valid && !r2.matched);

        const auto r3 = evaluate(json::parse(R"({"when":{"unknownField":"x"}})"), mods, true);
        assert(!r3.valid && !r3.matched);

        const auto r4 = evaluate(json::parse(R"({"when":{"loader":"bogus","mod":"x"}})"), mods, true);
        assert(!r4.valid && !r4.matched);

        const auto r5 = evaluate(json::parse(R"({"when":null})"), mods, true);
        assert(!r5.valid && !r5.matched);

        const auto r6 = evaluate(json::parse(R"({"when":{"side":"server","installed":false}})"), mods, true);
        assert(!r6.valid && !r6.matched);
    }

    // 6. C++ / C# SemVer & edge-case parity matrix (mirrors SkillsFileConditionsTests.cs verbatim)
    {
        const auto parity_mods = parse_known_mods(R"([
            {"id":"flameborn-skills","loader":"shroudforge","version":"2.1.0","installed":true,"enabled":true},
            {"id":"pre-mod","loader":"kiln","version":"2.0.0-alpha.1","installed":true,"enabled":true},
            {"id":"zero-mod","loader":"kiln","version":"0.2.5","installed":true,"enabled":true},
            {"id":"unversioned","loader":"shroudforge","version":"","installed":true,"enabled":true},
            {"id":"multi-mod","loader":"eml","version":"1.0.0","installed":true,"enabled":false},
            {"id":"multi-mod","loader":"shroudforge","version":"2.5.0","installed":true,"enabled":false}
        ])");
        struct Case {
            const char* json;
            bool is_server;
            bool valid;
            bool matched;
        };
        const Case cases[] = {
            // Bare version = caret range (2.1.0 matches 2.0.0 bare, exact requires =2.0.0)
            {R"({"when":{"shroudforgeMod":"flameborn-skills","version":"2.0.0"}})", true, true, true},
            {R"({"when":{"shroudforgeMod":"flameborn-skills","version":"=2.0.0"}})", true, true, false},
            // Spaces after comparator
            {R"({"when":{"shroudforgeMod":"flameborn-skills","version":">= 2.0 < 3.0"}})", true, true, true},
            // Hyphen range
            {R"({"when":{"shroudforgeMod":"flameborn-skills","version":"1.5.0 - 2.5.0"}})", true, true, true},
            {R"({"when":{"shroudforgeMod":"flameborn-skills","version":"1.0.0 - 2.0.9"}})", true, true, false},
            // Interval notation
            {R"json({"when":{"shroudforgeMod":"flameborn-skills","version":"[2.0.0,3.0.0)"}})json", true, true, true},
            {R"json({"when":{"shroudforgeMod":"flameborn-skills","version":"[2.1.0]"}})json", true, true, true},
            // Ruby tilde ~>
            {R"({"when":{"shroudforgeMod":"flameborn-skills","version":"~>2.1"}})", true, true, true},
            // Exclusive upper bound excludes pre-releases of that version (<2.0.0 rejects 2.0.0-alpha.1)
            {R"({"when":{"kilnMod":"pre-mod","version":"^1.0.0"}})", true, true, false},
            {R"({"when":{"kilnMod":"pre-mod","version":"<2.0.0"}})", true, true, false},
            // Caret on 0-major: ^0 means <1.0.0-0, ^0.2 means >=0.2.0 <0.3.0-0
            {R"({"when":{"kilnMod":"zero-mod","version":"^0"}})", true, true, true},
            {R"({"when":{"kilnMod":"zero-mod","version":"^0.2"}})", true, true, true},
            {R"({"when":{"kilnMod":"zero-mod","version":"^0.1"}})", true, true, false},
            // Partial > and <=: <=2.1 includes 2.1.0, >2.1 excludes 2.1.0
            {R"({"when":{"shroudforgeMod":"flameborn-skills","version":"<=2.1"}})", true, true, true},
            {R"({"when":{"shroudforgeMod":"flameborn-skills","version":">2.1"}})", true, true, false},
            // Wildcard "*" matches even an unversioned mod
            {R"({"when":{"shroudforgeMod":"unversioned","version":"*"}})", true, true, true},
            {R"({"when":{"shroudforgeMod":"unversioned","version":">=1.0"}})", true, true, false},
            // Leading zero rejected in SemVer
            {R"({"when":{"shroudforgeMod":"flameborn-skills","version":"02.1.0"}})", true, false, false},
            // installed: true with multiple entries across loaders picks the one matching version range
            {R"({"when":{"mod":"multi-mod","installed":true,"version":"^2.0"}})", true, true, true},
            {R"({"when":{"mod":"multi-mod","installed":true,"version":"^1.0"}})", true, true, true},
            {R"({"when":{"mod":"multi-mod","installed":true,"version":"^3.0"}})", true, true, false},
            // Null condition rejected
            {R"({"unless":null})", false, false, false},
        };
        for (const auto& tc : cases) {
            const auto r = evaluate(json::parse(tc.json), parity_mods, tc.is_server);
            assert(r.valid == tc.valid && r.matched == tc.matched);
        }
    }

    std::printf("test_file_conditions: PASS\n");
    return 0;
}
