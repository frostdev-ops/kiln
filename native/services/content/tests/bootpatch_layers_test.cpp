// SPDX-License-Identifier: MIT
// The boot patch into the real kiln.assets store: a resource a mod replaces whole and another mod's patch changes. The boot
// patch reads the served copy (the mod's), writes the patch into it and puts it back as Kiln's layer, which the game has to get
// (and has to lose again with the mod whose copy it was made from). bootpatch_test.cpp's fakes, without its main.
#define main bootpatch_test_main
#include "bootpatch_test.cpp"
#undef main
#include "bootpatch_layers.h"

int main() {
    try {
        types();
        boot.header.size = sizeof(boot);
        boot.active_plan = [](KilnStr, uint64_t*) -> const void* { return active; };
        boot.activation_fault = [](KilnOwner, KilnStr mod, KilnStr, KilnStr key, KilnStr reason) -> KilnResult {
            faults.push_back({str(mod), str(key), str(reason)});
            return KILN_OK;
        };
        asset.header.size = sizeof(asset);
        asset.when_resources_ready = [](void(KILN_CALL*)(void*), void*) -> KilnResult { return KILN_OK; };
        asset.resource_data = &layers::data;
        asset.resource_put = &layers::put;
        caps.report = [](KilnOwner, KilnStr, uint32_t, uint32_t, KilnStr text) -> KilnResult { row_text = str(text); return KILN_OK; };
        api.build_info = [](KilnBuildInfo* out) -> KilnResult { out->side = process_side; return KILN_OK; };
        api.service = [](KilnStr name, uint32_t version) -> const void* {
            return str(name) == "kiln.internal.assets" ? layers::internal_table() : service(name, version);
        };
        g_api = &api;

        KilnAssetKey key{};
        std::memset(key.guid, 1, sizeof key.guid);  // "fixture" (guid_parse)
        key.type = 1;                               // fnv1a
        layers::start(key, &vanilla, sizeof vanilla);
        const auto now = [&] {
            const std::string s = layers::served(key);
            Res r{};
            std::memcpy(&r, s.data(), std::min(s.size(), sizeof r));
            return r;
        };
        const Res whole{5, 7};  // the mod's copy: its own value and marks
        const auto patch = docs_of({{"a", "k1", plain({{"set", {{"value", 42}}}})}});
        for (const uint32_t side : {KILN_SIDE_CLIENT, KILN_SIDE_SERVER}) {
            process_side = side;
            layers::mod_replaces(key, &whole, sizeof whole);
            run(patch);
            check(now().value == 42 && now().marks == 7, "the game gets the mod's copy with the patch in it");
            layers::mod_removed();
            check(now().value == vanilla.value && now().marks == vanilla.marks, "the mod removed: the game's own, none of the mod's bytes");
            check(layers::said("without the changes of a until the next start", "01010101-0101-0101-0101-010101010101"),
                  "kiln.log names the resource and the mod whose patch went with it");
        }
    } catch (const std::exception& e) {
        std::printf("bootpatch-layers-test: FAIL %s (after %d checks)\n", e.what(), checks);
        return 1;
    }
    std::printf("bootpatch-layers-test: %d checks passed\n", checks);
}
