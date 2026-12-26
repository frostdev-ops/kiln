// SPDX-License-Identifier: MIT
// Which tree kiln.skills builds its nodes into, on the host: skills.cpp's own before_load, read_vanilla_locked, follow_tree_locked
// and name_tree_mods (tree_served_test.sh takes them out of the file) against the real kiln.assets store. The build itself is
// tree_edit_test.cpp's; here it adds "+nodes" to the tree it is given. A mod replaces the tree whole; what the game gets has to
// hold that mod's tree and Kiln's nodes, also after the mod is reloaded, removed or followed by another one's tree.
#define main store_test_main
#include "../../assets/tests/test_store.cpp"
#undef main
#include "tree.h"

namespace kiln::skills {
json summary(const uint8_t*, size_t) { return json::object(); }
std::string guid_str(const uint8_t*) { return "tree"; }
bool guid_parse(const std::string&, uint8_t out[16]) {  // the only GUID skills.cpp parses here: the game's own tree
    std::memset(out, 0x42, 16);
    return true;
}
}  // namespace kiln::skills

namespace sk {
using namespace kiln::skills;
constexpr KilnOwner kSkills = 108, kMod = 104, kOther = 110;
const KilnApi* g_api = nullptr;
KilnOwner g_owner = kSkills;
const KilnAssetsApi* A = nullptr;
std::mutex g_mu;
struct {
    size_t guid = 0;
} L;
struct LiveTree {
    uintptr_t tree;
    uint32_t kind;
};
std::vector<LiveTree> g_live;
std::vector<std::unique_ptr<Def>> g_defs;
std::vector<std::unique_ptr<LinkDef>> g_links;
std::vector<std::unique_ptr<EditDef>> g_edits;
std::vector<uint8_t> g_vanilla, g_built;
uint8_t g_key_guid[16] = {}, g_vanilla_guid[16] = {};
bool g_have_key = false, g_served = false, g_dirty = true;
uint64_t g_builds = 0, g_worlds = 0;
Built g_last;
bool g_read(const void* src, void* dst, size_t n) { return std::memcpy(dst, src, n) != nullptr; }
KilnStr kstr(const char* s) { return KilnStr{s, std::strlen(s)}; }
KilnStr kstr(const std::string& s) { return KilnStr{s.data(), s.size()}; }
void late_whole(const std::string&) {}
uint32_t kind_of_tree(uintptr_t) { return KILN_WORLD_SERVER; }
void run_prepare_once() {}  // 1.0's pre-tree-build callback (kiln#389): no mod registers one here
#define SI(...) ((void)0)
#define SW(...) ((void)0)
#include "tree_served_names.inc"
void rebuild_locked(const char*) {  // skills.cpp's, with a build that only adds "+nodes"
    ++g_builds;
    g_dirty = false;
    for (auto& d : g_defs) d->state = kInTree;
    KilnAssetKey key{};
    std::memcpy(key.guid, g_key_guid, 16);
    key.type = 0xe4b6994fu;
    std::vector<uint8_t> bytes = g_vanilla;
    for (const char c : std::string_view("+nodes")) bytes.push_back(static_cast<uint8_t>(c));
    name_tree_mods(key);
    g_served = A->resource_put(g_owner, &key, bytes.data(), bytes.size(), KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_GAME_LAYOUT) == KILN_OK;
    g_built = g_served ? bytes : std::vector<uint8_t>{};
}
#include "tree_served_load.inc"
#include "tree_served_early.inc"
}  // namespace sk

namespace {
uintptr_t g_world = 1;  // 0: the world of the live trees is gone
OwnerNameRec name_of(KilnOwner o) {
    if (o == sk::kSkills) return {"", "kiln.skills", 1, true, true, {}};
    if (o == sk::kMod) return {"tree-mod", "tree-mod", 1, true, false, {}};
    if (o == sk::kOther) return {"other-tree", "other-tree", 1, true, false, {}};
    return {};
}
KilnAssetsInternalApi g_internal{};
const void* KILN_CALL services(KilnStr name, uint32_t version) {
    if (std::string_view(name.ptr, name.len) == KILN_ASSETS_INTERNAL_SERVICE) return &g_internal;
    return fake_service(name, version);
}
}  // namespace

int main() {
    KilnApi api{};
    api.log = log_line;
    api.service = services;
    api.world = [](uint32_t) -> uintptr_t { return g_world; };
    g_api = &api;
    g_self = 1;
    set_owner_names(&name_of);
    g_internal.header = {sizeof g_internal, KILN_ASSETS_INTERNAL_VERSION};
    g_internal.composed_by = [](const KilnAssetKey* k, KilnStr mods, uint32_t again) { store_composed_by(k, mods, again); };
    g_internal.serves = [](KilnOwner o, const KilnAssetKey* k) -> uint32_t { return store_serves(o, k); };
    KilnAssetsApi assets{};
    assets.header.size = sizeof assets;
    assets.resource_put = [](KilnOwner o, const KilnAssetKey* k, const void* d, size_t n, uint32_t f) { return op_resource_put(o, k, d, n, f); };
    assets.resource_remove = [](KilnOwner o, const KilnAssetKey* k) { return op_resource_remove(o, k); };
    assets.resource_read = [](const KilnAssetKey* k, void* b, size_t c, size_t* n) { return op_resource_read(k, b, c, n); };
    sk::g_api = &api;
    sk::A = &assets;

    uint8_t tree_object[16];  // the game's SkillTree: its resource's GUID (L.guid 0)
    std::memset(tree_object, 0x42, 16);
    Key tree{};
    std::memset(tree.g, 0x42, 16);
    tree.type = 0xe4b6994fu;
    const std::string game = "THE GAME'S OWN TREE", whole = "A MOD'S WHOLE TREE, 1", whole2 = "A MOD'S WHOLE TREE, 2", other = "ANOTHER MOD'S WHOLE TREE";
    g_game[tree] = {7001, game};
    g_S = 1;
    on_resource_system_ready(1);
    auto def = std::make_unique<sk::Def>();
    def->owner_id = "node-mod";
    sk::g_defs.push_back(std::move(def));
    const auto served = [&] {
        const std::string h = by_handle(7001);
        return h == "<not served>" ? game : h;
    };
    const auto loads = [&] {  // a world loads its tree, and stops again: before_load, then the game's own loader reads the resource
        g_world = 1;
        sk::before_load(tree_object);
        const std::string got = served();
        g_world = 0;
        sk::g_live.clear();
        return got;
    };
    const auto expect = [&](const std::string& got, const std::string& want, const char* what) { check(got == want, std::string(what) + ": " + got); };
    const auto over = [&](KilnOwner o, const std::string& bytes) {
        check(put(o, tree, bytes, KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "a mod puts its whole tree");
    };

    over(sk::kMod, whole);
    std::thread([] {  // the join handshake reads the tree before a world does, on another thread
        std::lock_guard lock(sk::g_mu);
        check(sk::read_vanilla_locked(), "read before a world did");
    }).join();
    expect(loads(), whole + "+nodes", "the first world: a mod's whole tree with Kiln's nodes in it");
    const uint64_t builds = sk::g_builds;
    expect(loads(), whole + "+nodes", "the next world: the same");
    check(sk::g_builds == builds, "and nothing is built again");

    size_t from = g_log.size();
    op_revert_owner(sk::kMod);
    check(logged(from, "without the changes of node-mod", "until the next world is loaded"), "that mod removed: kiln.log names the mod whose nodes are gone, and until when");
    expect(served(), game, "none of the removed mod's bytes");
    {
        std::lock_guard lock(sk::g_mu);
        sk::follow_tree_locked();
        check(!sk::g_served && sk::g_dirty && sk::g_defs[0]->state == sk::kPending, "kiln.skills knows (its status and the join check ask)");
        check(std::string(sk::g_vanilla.begin(), sk::g_vanilla.end()) == game, "and has read the tree the next world gets");
    }
    expect(loads(), game + "+nodes", "the next world: the game's tree with Kiln's nodes");

    over(sk::kMod, whole);
    expect(loads(), whole + "+nodes", "a mod's whole tree put after Kiln's nodes were built: the next world has both");
    over(sk::kMod, whole2);
    expect(served(), whole2, "that mod reloaded with another tree: its new one is served");
    expect(loads(), whole2 + "+nodes", "and has Kiln's nodes from the next world on");
    over(sk::kOther, other);
    expect(loads(), other + "+nodes", "another mod's whole tree after it: Kiln's nodes are in the one served");
    op_revert_owner(sk::kOther);
    expect(loads(), whole2 + "+nodes", "that one removed: back in the first mod's");

    g_world = 1;  // a world holds the tree: Kiln's answers stay about that one
    sk::before_load(tree_object);
    over(sk::kMod, whole);
    {
        std::lock_guard lock(sk::g_mu);
        sk::follow_tree_locked();
        check(sk::g_served && std::string(sk::g_built.begin(), sk::g_built.end()) == whole2 + "+nodes", "while a world holds a tree nothing changes");
    }
    sk::g_live.clear();  // it stops (on_world)
    expect(loads(), whole + "+nodes", "the next world: the mod's tree as it is now");

    std::printf("tree-served-test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
