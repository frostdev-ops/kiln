// SPDX-License-Identifier: MIT
// Host test of native_hosts.h: parse_hosts, what a failed host leaves in kiln/state/greeneye.json, and the
// KilnApi.engine_host ABI layout. Which mod hosts is the loader's own code: schema/fixtures/native-hosts runs it
// under Wine (native/spikes/proxyhost/run.py native_hosts_fixture).
#include <cstddef>
#include <cstdio>
#include <string>
#include <vector>

#include "kiln_api.h"
#include "native_hosts.h"

static_assert(sizeof(KilnEngineHostInfo) == 40, "KilnEngineHostInfo size");
static_assert(offsetof(KilnEngineHostInfo, size) == 0, "size offset");
static_assert(offsetof(KilnEngineHostInfo, phase) == 4, "phase offset");
static_assert(offsetof(KilnEngineHostInfo, id) == 8, "id offset");
static_assert(offsetof(KilnEngineHostInfo, name) == 24, "name offset");
static_assert(offsetof(KilnApi, engine_host) == 224 && sizeof(KilnApi) == 232, "engine_host appended after run_idle");

using namespace kiln::native_mods::hosts;
using nlohmann::json;

static int g_checks = 0, g_failures = 0;

static void check(bool ok, const std::string& what) {
    ++g_checks;
    if (!ok) {
        ++g_failures;
        std::printf("FAIL: %s\n", what.c_str());
    }
}

static void test_parse_hosts_and_failed_state() {
    std::vector<std::string> out;
    std::string err;
    check(parse_hosts(json::object(), &out, &err) && out.empty(), "absent hosts -> empty");
    check(parse_hosts(json{{"hosts", nullptr}}, &out, &err) && out.empty(), "null hosts -> empty");
    check(parse_hosts(json{{"hosts", {"greeneye", "flame"}}}, &out, &err) && out.size() == 2,
          "valid hosts list parsed");
    check(!parse_hosts(json{{"hosts", "greeneye"}}, &out, &err), "non-array rejected");
    check(!parse_hosts(json{{"hosts", {"greeneye", "greeneye"}}}, &out, &err), "duplicate rejected");
    check(!parse_hosts(json{{"hosts", {"Greeneye"}}}, &out, &err), "uppercase rejected");
    check(!parse_hosts(json{{"hosts", {""}}}, &out, &err), "empty string rejected");
    check(!parse_hosts(json{{"hosts", {"1bad"}}}, &out, &err), "digit start rejected");

    // Failed host greeneye.json preserves existing mods from kiln-greeneye's early write while keeping disabled entries disabled
    const json early = {
        {"format", 1},
        {"plugin", "kiln-greeneye"},
        {"status", "stepped aside"},
        {"steppedAside", true},
        {"mods",
         json::array({
             {{"id", "map-mod"}, {"name", "Map Mod"}, {"status", "stepped aside"}, {"folder", "Z:\\lib\\map-mod"}},
             {{"id", "off-mod"}, {"name", "Off Mod"}, {"status", "disabled"}, {"folder", "Z:\\lib\\off-mod"}},
         })},
    };
    const json failed = build_failed_host_greeneye_json(&early, {}, "my-host", "My Host", "client", 1234, 999999,
                                                        "kiln_native_init returned 1");
    check(failed["format"] == 1 && failed["plugin"] == "my-host" && failed["hostName"] == "My Host",
          "failed host header");
    check(failed["status"] == "failed" && failed["hostFailed"] == true && failed["steppedAside"] == false,
          "failed host flags");
    check(failed["reason"] == "My Host was to host them and failed: kiln_native_init returned 1",
          "failed host sentence");
    check(failed["failed"] == 1 && failed["started"] == 0, "failed count excludes disabled");
    check(failed["mods"][0]["status"] == "failed" &&
              failed["mods"][0]["reason"] == "My Host was to host them and failed: kiln_native_init returned 1",
          "active mod marked failed with host sentence");
    check(failed["mods"][1]["status"] == "disabled", "disabled mod kept disabled");

    // Without an early kiln-greeneye file, falls back to profile_mods
    const json failed_no_plugin = build_failed_host_greeneye_json(
        nullptr, {{"find-mod", "Z:\\lib\\find-mod"}}, "my-host", "My Host", "client", 1234, 999999,
        "host.dll failed to load");
    check(failed_no_plugin["mods"].size() == 1 && failed_no_plugin["mods"][0]["id"] == "find-mod" &&
              failed_no_plugin["mods"][0]["status"] == "failed",
          "fallback to profile_mods without early greeneye.json");
}

static void test_standing() {
    const json plugin = {{"plugin", "kiln-greeneye"}, {"pid", 77}};
    json aside = plugin;
    aside["hostedBy"] = {{"id", "my-host"}, {"name", "My Host"}};
    check(standing(json(), "my-host", 77, 0) == Standing::None, "no file");
    check(standing(json("text"), "my-host", 77, 0) == Standing::None, "not an object");
    check(standing(aside, "my-host", 77, 0) == Standing::StoodAside, "stood aside for this host");
    check(standing(aside, "other-host", 77, 0) == Standing::Handled, "stood aside for another");
    check(standing(plugin, "my-host", 77, 0) == Standing::Handled, "kiln-greeneye's own answer");
    check(standing(aside, "my-host", 78, 0) == Standing::None, "an earlier start's file");
    check(standing(json{{"plugin", "kiln-greeneye"}}, "my-host", 77, 0) == Standing::None, "kiln-greeneye unstamped");
    check(standing(json{{"plugin", "my-host"}}, "my-host", 77, 0) == Standing::Host, "the host's own, unstamped");
    check(standing(json{{"plugin", "my-host"}, {"pid", 78}}, "my-host", 77, 0) == Standing::None, "the host's, earlier start");
    check(standing(json{{"plugin", 3}, {"pid", "x"}, {"hostedBy", 4}}, "my-host", 77, 0) == Standing::Host, "wrong types");
    // Wine hands out the same pid from start to start: a file older than this process is the start before's.
    const int64_t began = 1'000'000;
    const auto at = [](json doc, int64_t ms) {
        doc["updatedUnixMs"] = ms;
        return doc;
    };
    const json own = {{"plugin", "my-host"}, {"pid", 77}};
    check(standing(at(aside, 940'000), "my-host", 77, began) == Standing::None, "same pid, stood aside a start before");
    check(standing(at(plugin, 940'000), "my-host", 77, began) == Standing::None, "same pid, handled a start before");
    check(standing(at(own, 940'000), "my-host", 77, began) == Standing::None, "same pid, the host's a start before");
    check(standing(at(json{{"plugin", "my-host"}}, 940'000), "my-host", 77, began) == Standing::None,
          "the host's, unstamped, a start before");
    check(standing(at(aside, 1'000'500), "my-host", 77, began) == Standing::StoodAside, "stood aside in this start");
    check(standing(at(plugin, 1'000'500), "my-host", 77, began) == Standing::Handled, "handled in this start");
    check(standing(at(own, 1'000'000), "my-host", 77, began) == Standing::Host, "the host's, of this start");
    check(standing(at(own, 999'100), "my-host", 77, began) == Standing::Host, "a time cut to whole seconds");
    check(standing(own, "my-host", 77, began) == Standing::Host, "without a time the pid decides");
    check(standing(at(aside, 940'000), "my-host", 77, 0) == Standing::StoodAside, "start time unknown: the pid decides");
}

int main() {
    test_parse_hosts_and_failed_state();
    test_standing();
    std::printf("native_hosts_test: %d passed, %d failed\n", g_checks - g_failures, g_failures);
    return g_failures == 0 ? 0 : 1;
}
