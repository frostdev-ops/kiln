// SPDX-License-Identifier: MIT
// kiln.assets for bootpatch_layers_test: the real store with the game faked as the store's own test fakes it (that test is
// included here without its main).
#define main store_test_main
#include "../../assets/tests/test_store.cpp"
#undef main
#include "bootpatch_layers.h"

namespace {
using namespace ka;
constexpr KilnOwner kContentOwner = 7, kModOwner = 101;  // 7: the boot patch test's g_owner
constexpr uint32_t kHandle = 9001;
OwnerNameRec layer_names(KilnOwner o) {  // the Gate's owner table, as kiln.assets asks it
    if (o == kContentOwner) return {"", "kiln.content", 1, true, true, {}};
    if (o == kModOwner) return {"new-mod", "new-mod", 1, true, false, {}};
    return {};
}
Key key_of(const KilnAssetKey& a) {
    Key k{};
    std::memcpy(k.g, a.guid, 16);
    k.type = a.type;
    k.part = a.part;
    return k;
}
}  // namespace

namespace layers {
void start(const KilnAssetKey& key, const void* vanilla, size_t len) {
    static KilnApi api{};
    api.log = log_line;
    api.service = fake_service;
    ka::g_api = &api;
    ka::g_self = 1;
    ka::set_owner_names(&layer_names);
    g_game[key_of(key)] = {kHandle, std::string(static_cast<const char*>(vanilla), len)};
    ka::g_S = 1;
    ka::on_resource_system_ready(1);
}
KilnResult data(const KilnAssetKey* key, const void** ptr, size_t* len) { return ka::op_resource_data(key, ptr, len); }
KilnResult put(KilnOwner owner, const KilnAssetKey* key, const void* bytes, size_t len, uint32_t flags) {
    return ka::op_resource_put(owner, key, bytes, len, flags);
}
void mod_replaces(const KilnAssetKey& key, const void* bytes, size_t len) {
    check(ka::op_resource_put(kModOwner, &key, bytes, len, KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "the mod's override");
}
void mod_removed() { ka::op_revert_owner(kModOwner); }
const void* internal_table() {
    static KilnAssetsInternalApi t{};
    t.header = {sizeof t, KILN_ASSETS_INTERNAL_VERSION};
    t.composed_by = [](const KilnAssetKey* key, KilnStr mods, uint32_t again) { ka::store_composed_by(key, mods, again); };
    t.serves = [](KilnOwner owner, const KilnAssetKey* key) -> uint32_t { return ka::store_serves(owner, key); };
    return &t;
}
bool said(const char* a, const char* b) { return logged(0, a, b); }
std::string served(const KilnAssetKey& key) { return by_handle(kHandle) == "<not served>" ? g_game[key_of(key)].bytes : by_handle(kHandle); }
}  // namespace layers
