// SPDX-License-Identifier: MIT
// kiln.assets' asset registry on the host (registry.h, DESIGN 6.1, decision 14): the real store (store.cpp, catalog.cpp,
// util.cpp) and registry.cpp, with the game faked as test_store.cpp fakes it (this file includes it, without its main). Every
// registration is a layer of one asset entry with its owner; the served layer is the store's (the last of a key or hash: old
// mods keep their bytes); the report names the layers, the winner and the conflict; removing a mod takes its layers off.
// No game, no Wine.
//   test_registry         every case, in order
#define main store_test_main
#include "test_store.cpp"
#undef main

#include <fstream>
#include <thread>

#include "nlohmann/json.hpp"
#include "registry.h"
#include "vfx_preflight.h"

namespace {
using nlohmann::json;

constexpr uint32_t kComposed = KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_GAME_LAYOUT;  // how Kiln's services put what they composed

// kiln.types for one made-up resource type: a struct whose "name" member is a blob string at +0 (as a TemplateResource's is)
constexpr uint32_t kFakeNamedType = 0x7e577e57u;
struct FakeNamed {
    static const KilnType* handle(uintptr_t n) { return reinterpret_cast<const KilnType*>(n); }
    static const KilnType* KILN_CALL by_hash(uint32_t hash) { return hash == kFakeNamedType ? handle(1) : nullptr; }
    static KilnResult KILN_CALL info(const KilnType* t, KilnTypeInfo* out) {
        *out = {};
        out->size = sizeof *out;
        out->kind = t == handle(1) ? KILN_TYPE_STRUCT : KILN_TYPE_BLOB_STRING;
        out->type_size = 8;
        out->field_count = t == handle(1) ? 1 : 0;
        return KILN_OK;
    }
    static KilnResult KILN_CALL field(const KilnType* t, uint32_t i, KilnTypeField* out) {
        if (t != handle(1) || i) return KILN_ERR_NOT_FOUND;
        *out = {KilnStr{"name", 4}, handle(2), 0};
        return KILN_OK;
    }
    const KilnTypesApi* api(KilnTypesApi* t) {
        t->header = {sizeof *t, KILN_TYPES_VERSION};
        t->type_by_hash = &by_hash;
        t->type_info = &info;
        t->type_field = &field;
        return t;
    }
};

// the Gate's owner table, as kiln.assets asks it in a game (gate_binder.cpp): owner -> mod, label, generation
std::map<KilnOwner, OwnerNameRec> g_names;
OwnerNameRec name_of(KilnOwner o) {
    const auto it = g_names.find(o);
    return it == g_names.end() ? OwnerNameRec{} : it->second;
}

json report() { return json::parse(store_registry_json()); }
const json* entry(const json& r, const std::string& id) {
    for (const json& e : r["entries"])
        if (e["id"] == id) return &e;
    return nullptr;
}
std::string layers_text(const json* e) {
    if (!e) return "<no entry>";
    std::string s;
    for (const json& l : (*e)["layers"])
        s += (s.empty() ? "" : ", ") + l.value("mod", l.value("who", std::string("?"))) + (l.value("served", false) ? "*" : "") +
             (l.contains("state") && l["state"] != "beneath" ? "(" + l["state"].get<std::string>() + ")" : "");
    return s;
}
}  // namespace

int main() {
    KilnApi api{};
    api.log = log_line;
    api.service = fake_service;
    g_api = &api;
    g_self = 1;
    set_owner_names(&name_of);
    const KilnOwner mod_a = 101, mod_b = 102, vfx_service = 103, gen1 = 104;
    g_names[mod_a] = {"retex-a", "retex-a", 0, true, false, {}};
    g_names[mod_b] = {"retex-b", "retex-b", 0, true, false, {}};
    g_names[vfx_service] = {"", "kiln.vfx", 1, true, false, {}};
    g_names[gen1] = {"new-mod", "new-mod", 1, true, false, {}};
    bool ok;
    const uint32_t item_type = type_hash("keen::ItemInfo", &ok);
    const uint32_t tex_type = type_hash("keen::RenderTextureResource", &ok);
    const Key item = key("22222222-3333-4444-5555-666666666666", item_type);
    const Key tex = key("66666666-7777-8888-9999-aaaaaaaaaaaa", tex_type);
    const Key fresh = key("44444444-5555-6666-7777-888888888888", item_type);
    g_game[item] = {kItemHandle, "GAME-ITEM"};
    g_game[tex] = {kIconHandle + 1, "GAME-TEX"};
    const std::string item_id = "game:resource.b5ce8765/22222222-3333-4444-5555-666666666666";
    const std::string tex_id = "game:texture/66666666-7777-8888-9999-aaaaaaaaaaaa";

    std::puts("-- 1: ids");
    {
        std::string why;
        const auto a = reg::parse_id(item_id, &why);
        check(a && a->form == reg::Id::Resource && a->type == item_type && std::memcmp(a->guid, item.g, 16) == 0 && a->part == 0,
              "a resource id names the key (type, GUID in the game's byte order, part)");
        check(reg::resource_id("game", item.type, item.g, 0, false) == item_id && reg::resource_id("game", tex.type, tex.g, 0, false) == tex_id,
              "and the key gives the id back (a kind with one type names the kind, any other type resource.<hash>)");
        check(reg::canonical(*reg::parse_id("retex-a:resource.b5ce8765/22222222-3333-4444-5555-666666666666", &why)) == reg::canonical(*a),
              "the namespace does not make another entry (one entry per key)");
        const auto p = reg::parse_id(item_id + "@24:4", &why);
        check(p && p->form == reg::Id::Place && p->offset == 24 && p->width == 4 && p->base == item_id, "a loaded scalar's id: <asset>@<offset>:<width>");
        check(!reg::parse_id(item_id + "@3:4", &why) && !reg::parse_id("game:wand/1", &why) && !reg::parse_id("nokind", &why) &&
                  !reg::parse_id("mod:file/../x.png", &why),
              "a misaligned scalar, an unknown kind, no kind, a path out of the folder: refused with a reason");
        const auto b = reg::parse_id("game:blob/85000-0a0b0c0d-01020304-a0b0c0d0", &why);
        check(b && b->form == reg::Id::Blob && b->size == 85000 && b->h0 == 0x0a0b0c0d && b->h2 == 0xa0b0c0d0, "a blob id names the hash");
        const auto f = reg::parse_id("retex-a:file/retex/Sword.png", &why);
        check(f && f->form == reg::Id::File && f->ns == "retex-a" && f->name == "retex/sword.png", "a file of the mod's assets folder");
        // INT3: the kinds with a capital (impactProgram, uiImage) parse as written (the id text is read lower case)
        const auto ip = reg::parse_id("game:impactProgram/22222222-3333-4444-5555-666666666666", &why);
        check(ip && ip->form == reg::Id::Resource && ip->kind == "impactProgram" && ip->type == 0xd4922d88u,
              "game:impactProgram/<guid>: a resource of keen::ImpactProgram (" + why + ")");
        const auto pr = reg::parse_id("my-mod:impactProgram/code/22222222-3333-4444-5555-666666666666", &why);
        check(pr && pr->form == reg::Id::Ref && pr->kind == "impactProgram" &&
                  reg::canonical(*pr) == "f:my-mod:impactProgram/code/22222222-3333-4444-5555-666666666666",
              "<mod>:impactProgram/<name>: a reference (" + why + ")");
        const auto ui = reg::parse_id("my-mod:uiImage/menu.icon", &why);
        check(ui && ui->form == reg::Id::Ref && ui->kind == "uiImage", "<mod>:uiImage/<name>: a reference (" + why + ")");
    }

    std::puts("-- 2: before the game's resources are up: layers are pending");
    {
        RegScope a({"resource", "manifest", "file:item.bin", "retex-a", "", ""});
        check(put(mod_a, item, "A-ITEM", KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "mod A's manifest override put");
    }
    json r = report();
    check(layers_text(entry(r, item_id)) == "retex-a*(pending)", "one layer, pending until the resource service is up: " + layers_text(entry(r, item_id)));
    g_S = 1;
    on_resource_system_ready(1);
    r = report();
    check(layers_text(entry(r, item_id)) == "retex-a*", "served once it is up: " + layers_text(entry(r, item_id)));

    std::puts("-- 3: two mods layer one asset: the later one is served, both are named, a conflict line");
    {
        RegScope b({"resource", "manifest", "file:item.bin", "retex-b", "", ""});
        check(put(mod_b, item, "B-ITEM", KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "mod B's override put");
    }
    check(read(item) == "B-ITEM" && by_handle(kItemHandle) == "B-ITEM", "the store serves B's bytes (unchanged rule: the last item of a key)");
    r = report();
    const json* e = entry(r, item_id);
    check(layers_text(e) == "retex-a, retex-b*", "the entry lists A beneath and B served: " + layers_text(e));
    check(e && (*e)["kind"] == "resource" && (*e)["game"] == true && (*e)["source"] == "file" && (*e)["winner"] == "retex-b",
          "kind resource, the game's asset, served from a mod's file, winner retex-b");
    check(e && (*e)["layers"][0]["origin"] == "manifest" && (*e)["layers"][0]["source"] == "file:item.bin" && (*e)["layers"][0]["generation"] == 0,
          "a layer names its origin, its file and its owner's generation");
    bool conflict = false;
    for (const json& c : r["conflicts"])
        conflict = conflict || (c["asset"] == item_id && c["winner"] == "retex-b" && c["losers"] == json::array({"retex-a"}) && c["kind"] == "overridden");
    check(conflict && r["counts"]["conflicts"] == 1, "registry.json's conflict line: retex-b over retex-a");

    std::puts("-- 4: the winner removed: the other one is served again, no conflict; both removed: no entry");
    op_revert_owner(mod_b);
    r = report();
    check(read(item) == "A-ITEM" && layers_text(entry(r, item_id)) == "retex-a*" && r["conflicts"].empty(), "A served alone: " + layers_text(entry(r, item_id)));
    op_revert_owner(mod_a);
    r = report();
    check(read(item) == "GAME-ITEM" && !entry(r, item_id) && r["counts"]["entries"] == 0, "the game's bytes again, no entry");

    std::puts("-- 5: a new resource is its mod's id; a code put says code; a skipped put is named");
    check(put(gen1, fresh, "NEW", KILN_ASSET_PUT_NEW) == KILN_OK, "a new resource");
    r = report();
    const std::string fresh_id = "new-mod:resource.b5ce8765/44444444-5555-6666-7777-888888888888";
    e = entry(r, fresh_id);
    check(e && (*e)["game"] == false && (*e)["source"] == "code" && (*e)["layers"][0]["generation"] == 1, "new-mod:..., source code, generation 1");
    check(put(gen1, item, "NEW-OVER-GAME", KILN_ASSET_PUT_NEW) == KILN_OK, "a 'new' put of a key the game has");
    r = report();
    e = entry(r, item_id);
    check(e && layers_text(e) == "new-mod(skipped: a new resource whose key the game has)" && (*e)["winner"].is_null(),
          "named as skipped, nothing served: " + layers_text(e));
    check(read(item) == "GAME-ITEM" && by_handle(kItemHandle) == "<not served>", "and the game's own bytes are what is read: " + read(item));
    check(put(gen1, fresh, "NEW-2", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && read(fresh) == "NEW-2", "an override of its own new resource");
    r = report();
    e = entry(r, fresh_id);
    check(layers_text(e) == "new-mod*" && (*e)["game"] == false, "is served, and not named as skipped: " + layers_text(e));
    op_revert_owner(gen1);

    std::puts("-- 5b: a mod's new resource another mod overrides: one entry, who made it and who replaces it, whichever came first");
    for (const bool first : {true, false}) {
        if (first) put(mod_a, fresh, "A-OVER", KILN_ASSET_PUT_OVERRIDE);
        put(mod_b, fresh, "B-MADE", KILN_ASSET_PUT_NEW);
        if (!first) put(mod_a, fresh, "A-OVER", KILN_ASSET_PUT_OVERRIDE);
        r = report();
        const std::string made_id = "retex-b:resource.b5ce8765/44444444-5555-6666-7777-888888888888";
        e = entry(r, made_id);
        check(layers_text(e) == "retex-b, retex-a*" && (*e)["game"] == false && (*e)["winner"] == "retex-a" && read(fresh) == "A-OVER" && r["counts"]["entries"] == 1,
              "one entry under its maker's id, the maker beneath, the override served: " + layers_text(e));
        const json one = json::parse(store_registry_entry(made_id), nullptr, false);
        check(one.is_object() && layers_text(&one) == "retex-b, retex-a*", "the single entry says the same");
        check(r["conflicts"].size() == 1 && r["conflicts"][0]["winner"] == "retex-a" && r["conflicts"][0]["text"].get<std::string>().find("the resource it replaces") != std::string::npos,
              "its conflict line: " + (r["conflicts"].empty() ? std::string("<none>") : r["conflicts"][0]["text"].get<std::string>()));
        op_revert_owner(mod_b);
        r = report();
        e = r["entries"].empty() ? nullptr : &r["entries"][0];
        check(e && layers_text(e) == "retex-a(skipped: an override of a resource the game does not have)", "its maker gone, the override is skipped: " + layers_text(e));
        op_revert_owner(mod_a);
    }

    std::puts("-- 6: blobs: an override of the game's blob by two owners; a new blob is its mod's");
    const HashK game_hash{8, 0x11, 0x22, 0x33};
    const KilnContentHash gh = kch(game_hash);
    check(op_blob_override(mod_a, &gh, "AAAAAAAA", 8) == KILN_OK && op_blob_override(mod_b, &gh, "BBBBBBBB", 8) == KILN_OK, "two overrides");
    r = report();
    const std::string blob_id = "game:blob/8-00000011-00000022-00000033";
    check(layers_text(entry(r, blob_id)) == "retex-a, retex-b*" && blob(game_hash) == "BBBBBBBB", "B served: " + layers_text(entry(r, blob_id)));
    op_revert_owner(mod_a);
    op_revert_owner(mod_b);

    std::puts("-- 7: a retexture's blob is a layer of the texture, not an asset of its own");
    {
        RegScope t({"texture", "manifest", "file:retex/a.png", "retex-a", "", tex_id});
        check(op_blob_override(mod_a, &gh, "TTTTTTTT", 8) == KILN_OK, "the texture's pixels overridden (same size)");
    }
    r = report();
    check(layers_text(entry(r, tex_id)) == "retex-a*" && !entry(r, blob_id), "a layer of " + tex_id + ", no blob entry: " + layers_text(entry(r, tex_id)));
    check(entry(r, tex_id) && (*entry(r, tex_id))["kind"] == "texture", "kind texture");
    op_revert_owner(mod_a);
    check(!entry(report(), tex_id), "and gone with its mod");

    std::puts("-- 8: references Kiln's services declare: an entry each, and a use of the asset they name");
    const Key vfx_key = key("77777777-8888-9999-aaaa-bbbbbbbbbbbb", type_hash("keen::RenderMaterialResource", &ok));
    check(put(vfx_service, vfx_key, "MATERIAL", KILN_ASSET_PUT_NEW) == KILN_OK, "kiln.vfx serves a mod's built material");
    const std::string vfx_res = "kiln:material/77777777-8888-9999-aaaa-bbbbbbbbbbbb";
    const std::string decl = R"({"id": "fx-mod:vfx/fire_burst", "asset": ")" + vfx_res + R"(", "mod": "fx-mod", "label": "fx-mod:fire_burst", "state": "registered"})";
    check(op_ref_declare(vfx_service, KilnStr{decl.data(), decl.size()}) == KILN_OK, "kiln.vfx declares the block's reference");
    r = report();
    e = entry(r, "fx-mod:vfx/fire_burst");
    check(e && (*e)["kind"] == "vfx" && (*e)["layers"][0]["mod"] == "fx-mod" && (*e)["layers"][0]["who"] == "kiln.vfx",
          "fx-mod:vfx/fire_burst: kind vfx, the mod's, by kiln.vfx");
    const json* target = entry(r, vfx_res);
    check(target && (*target).contains("usedBy") && (*target)["usedBy"] == json::array({"fx-mod:vfx/fire_burst"}),
          "the VFX resource is used by the reference: " + (target ? target->dump() : std::string("<none>")));
    const std::string bad = R"({"id": "game:texture/66666666-7777-8888-9999-aaaaaaaaaaaa"})";
    check(op_ref_declare(vfx_service, KilnStr{bad.data(), bad.size()}) == KILN_ERR_INVALID_ARGUMENT, "a reference id is <mod>:<kind>/<name>, not a resource's");
    const std::string rid = "fx-mod:vfx/fire_burst";
    check(op_ref_remove(vfx_service, KilnStr{rid.data(), rid.size()}) == KILN_OK && !entry(report(), rid), "removed by its declarer");
    check(op_ref_declare(vfx_service, KilnStr{decl.data(), decl.size()}) == KILN_OK, "declared again");
    op_revert_owner(vfx_service);
    r = report();
    check(!entry(r, rid) && !entry(r, vfx_res), "and gone with its owner, as the resource");

    std::puts("-- 9: one entry's JSON (the Gate kind's journal)");
    {
        RegScope a({"resource", "gate", "game:resource.b5ce8765/22222222-3333-4444-5555-666666666666", "retex-a", "", ""});
        check(put(mod_a, item, "A2", KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "a Gate layer");
    }
    const std::string one = store_registry_entry(item_id);
    check(!one.empty() && json::parse(one)["layers"][0]["origin"] == "gate", "store_registry_entry gives the entry: " + one.substr(0, 120));
    check(store_registry_entry(ak(item)) == one, "by the resource's key: the same entry");
    check(store_registry_entry(fresh_id).empty(), "no entry, no JSON");
    const uint64_t g0 = store_registry_generation();
    op_revert_owner(mod_a);
    check(store_registry_generation() > g0, "the generation moves with a layer");

    std::puts("-- 10: the report follows registry.json's schema (schema/state-registry.schema.json \"assets\" and its $defs)");
    {
        RegScope a({"resource", "manifest", "file:item.bin", "retex-a", "", ""});
        put(mod_a, item, "A", KILN_ASSET_PUT_OVERRIDE);
    }
    {
        RegScope b({"resource", "manifest", "file:item.bin", "retex-b", "a label", ""});
        put(mod_b, item, "B", KILN_ASSET_PUT_OVERRIDE);
    }
    std::string path = __FILE__;
    path = path.substr(0, path.rfind('/')) + "/../../../../schema/state-registry.schema.json";
    std::ifstream in(path);
    const json schema = json::parse(in, nullptr, false);
    check(schema.is_object() && schema["properties"].contains("assets"), "registry.json's schema has the assets member");
    if (schema.is_object() && schema["properties"].contains("assets")) {
        const json& top = schema["properties"]["assets"];
        const json& defs = schema["$defs"];
        auto fits = [](const json& obj, const json& spec, std::string* bad) {
            for (const auto& [k, v] : obj.items())
                if (!spec["properties"].contains(k)) return *bad = "unknown member " + k, false;
            for (const json& k : spec.value("required", json::array()))
                if (!obj.contains(k.get<std::string>())) return *bad = "missing " + k.get<std::string>(), false;
            return true;
        };
        r = report();
        std::string bad;
        bool all = fits(r, top, &bad) && fits(r["counts"], top["properties"]["counts"], &bad);
        for (const json& e : r["entries"]) {
            all = all && fits(e, defs["assetEntry"], &bad);
            for (const json& l : e["layers"]) all = all && fits(l, defs["assetLayer"], &bad);
            const json kinds = defs["assetEntry"]["properties"]["kind"]["enum"];
            all = all && std::find(kinds.begin(), kinds.end(), e["kind"]) != kinds.end();
        }
        for (const json& c : r["conflicts"]) all = all && fits(c, defs["assetConflict"], &bad);
        check(all && !r["conflicts"].empty(), "every member of the report is one the schema names, every required one there" + (bad.empty() ? "" : ": " + bad));
    }
    op_revert_owner(mod_a);
    op_revert_owner(mod_b);

    std::puts("-- 12: two stacks (owner Q1, DESIGN 3.2): a new-SDK mod's layer sits above every old-SDK layer, whatever the order");
    {
        // gen1 ("new-mod", generation 1) registers first, the old mods (generation 0) later: today's rule would serve the last
        check(put(gen1, item, "NEW-1", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && put(mod_a, item, "OLD-A", KILN_ASSET_PUT_OVERRIDE) == KILN_OK &&
                  put(mod_b, item, "OLD-B", KILN_ASSET_PUT_OVERRIDE) == KILN_OK,
              "a generation-1 override, then two generation-0 overrides of the same key");
        check(read(item) == "NEW-1" && by_handle(kItemHandle) == "NEW-1",
              "the generation-1 layer is served over the later generation-0 ones: " + read(item) + " / " + by_handle(kItemHandle));
        r = report();
        e = entry(r, item_id);
        check(layers_text(e) == "new-mod*, retex-a, retex-b" && e && (*e)["winner"] == "new-mod",
              "the report serves new-mod, the old mods beneath: " + layers_text(e));
        bool line = false;
        for (const json& c : r["conflicts"])
            if (c["asset"] == item_id)
                line = c["winner"] == "new-mod" && c["losers"] == json::array({"retex-a", "retex-b"}) &&
                       c["text"].get<std::string>().find("new-SDK") != std::string::npos;
        check(line, "its conflict line says the new-SDK layer sits above the old-SDK ones");
        op_revert_owner(gen1);
        check(read(item) == "OLD-B" && layers_text(entry(report(), item_id)) == "retex-a, retex-b*",
              "the generation-1 mod removed: the old mods keep today's order (the last one, B): " + read(item));
        op_revert_owner(mod_a);
        op_revert_owner(mod_b);
        check(read(item) == "GAME-ITEM", "all removed: the game's bytes");

        // blobs: the same rule, and the content catalog names the served registration
        const HashK hh{8, 0x44, 0x55, 0x66};
        const KilnContentHash kh = kch(hh);
        check(op_blob_override(gen1, &kh, "NNNNNNNN", 8) == KILN_OK && op_blob_override(mod_a, &kh, "AAAAAAAA", 8) == KILN_OK,
              "a generation-1 blob override, then a generation-0 one");
        check(blob(hh) == "NNNNNNNN", "the generation-1 blob is served: " + blob(hh));
        KilnBlobCatalogInfo ci = cat_info();
        KilnHandle ch = 0;
        check(op_catalog_open(mod_a, KILN_BLOB_CATALOG_REGISTRATIONS_ONLY, &ch, &ci) == KILN_OK, "the catalog opens");
        const std::vector<KilnBlobCatalogEntry> all = cat_all(ch, ci.total);
        const KilnBlobCatalogEntry* ce = cat_find(all, hh);
        check(ce && ce->selected_owner == gen1, "the catalog's served registration is the generation-1 one");
        op_catalog_close(ch);
        r = report();
        check(entry(r, "game:blob/8-00000044-00000055-00000066") &&
                  layers_text(entry(r, "game:blob/8-00000044-00000055-00000066")) == "new-mod*, retex-a",
              "the report agrees: " + layers_text(entry(r, "game:blob/8-00000044-00000055-00000066")));
        op_revert_owner(gen1);
        check(blob(hh) == "AAAAAAAA", "the generation-1 mod removed: the old mod's blob is served");
        op_revert_owner(mod_a);

        // a manifest's folder owner (no rule names it: the Gate does not know its generation) takes its folder's kiln.mod.json
        const KilnOwner folder = 106;
        {
            RegScope m({"resource", "manifest", "file:item.bin", "new-data", "", "", 1});
            check(put(folder, item, "NEW-DATA", KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "a generation-1 data-only mod's assets.json override");
        }
        check(put(mod_a, item, "OLD-A", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && read(item) == "NEW-DATA",
              "served over a later generation-0 override: " + read(item));
        r = report();
        e = entry(r, item_id);  // r keeps the report: entry() points into it
        check(e && (*e)["layers"][0]["generation"] == 1 && (*e)["layers"][1]["generation"] == 0, "the report names each layer's generation");
        op_revert_owner(folder);
        op_revert_owner(mod_a);

        // a Kiln service acting for a mod (kiln.vfx's cook) takes that mod's generation, never its own: an old mod's layer it
        // serves keeps today's place (the last registration), a new mod's sits above the old ones
        g_names[vfx_service].service = true;
        static std::map<std::string, int> mod_gens = {{"old-fx", 0}, {"new-fx", 1}};
        set_mod_generations([](const std::string& m) { return mod_gens.count(m) ? mod_gens[m] : 0; });
        const KilnAssetKey ik = ak(item);
        check(put(mod_a, item, "OLD-A", KILN_ASSET_PUT_OVERRIDE) == KILN_OK &&
                  op_vfx_resource_put(vfx_service, KilnStr{"old-fx", 6}, &ik, "VFX-OLD", 7, KILN_ASSET_PUT_OVERRIDE) == KILN_OK &&
                  read(item) == "VFX-OLD",
              "kiln.vfx for an old mod, after an old mod: the later one, as today: " + read(item));
        check(put(mod_b, item, "OLD-B", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && read(item) == "OLD-B",
              "a later old mod's layer is served over it (the service's own generation does not lift it): " + read(item));
        op_revert_owner(vfx_service);
        check(op_vfx_resource_put(vfx_service, KilnStr{"new-fx", 6}, &ik, "VFX-NEW", 7, KILN_ASSET_PUT_OVERRIDE) == KILN_OK &&
                  put(mod_a, item, "OLD-A2", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && read(item) == "VFX-NEW",
              "kiln.vfx for a new mod: above the old mods, whatever the order: " + read(item));
        op_revert_owner(vfx_service);
        op_revert_owner(mod_a);
        op_revert_owner(mod_b);
        set_mod_generations(nullptr);
        g_names[vfx_service].service = false;
        check(read(item) == "GAME-ITEM", "all removed: the game's bytes");
    }

    // A Kiln service's layer composed over the served copy (the boot patch's writes: patches, combat bodies, registry writes)
    // takes the generation of the copy it was made from, sits right above it, and goes with it. Before, it was generation 0 and
    // never served over a new-SDK mod's whole copy.
    const KilnOwner content = 107, skills = 108, bootpack = 109 /* no name: kiln.quests' per-mod owner */, newer = 110;
    g_names[content] = {"", "kiln.content", 1, true, true, {}};
    g_names[skills] = {"", "kiln.skills", 1, true, true, {}};
    g_names[newer] = {"newer-mod", "newer-mod", 1, true, false, {}};
    // the writers' way: read what is served, change it, put it back
    const auto compose = [](KilnOwner o, const Key& k, const std::string& add, uint32_t flags = kComposed) {
        const std::string was = data(k);
        check(put(o, k, was + add, flags) == KILN_OK, "composed: " + add);
    };
    const auto over = [](KilnOwner o, const Key& k, const std::string& bytes) {
        check(put(o, k, bytes, KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "a whole copy: " + bytes);
    };
    // what resource_read and the game's own handle lookup give (no item of Kiln's behind the handle: the game's own bytes)
    const auto expect = [](const Key& k, const std::string& want, const std::string& what) {
        const std::string r = read(k);
        std::string h = by_handle(g_game[k].handle);
        if (h == "<not served>") h = g_game[k].bytes;
        check(r == want && h == want, what + ": " + r + (r == h ? "" : " / by handle " + h));
    };
    const auto clear = [&] {
        for (const KilnOwner o : {mod_a, mod_b, gen1, newer, content, skills, bootpack, vfx_service}) op_revert_owner(o);
    };
    const std::string gone = "until the next start", covered = "whole after the changes of";
    const auto lines = [](const std::string& a) {
        size_t n = 0;
        for (const std::string& l : g_log) n += l.find(a) != std::string::npos;
        return n;
    };
    // a game resource of its own for a case: `what` 1 to 255, i its number
    const auto own_key = [&](int what, int i) {
        char g[40];
        std::snprintf(g, sizeof g, "e%07x-0000-4000-8000-%012d", what, i);
        const Key k = key(g, item_type);
        g_game[k] = {static_cast<uint32_t>(5000 + what * 100 + i), "G"};
        return k;
    };
    // the conflict list's entry for an asset: "<winner> over <losers>", "" when it is not listed
    const auto rivals = [](const json& rep, const std::string& id) {
        for (const json& c : rep["conflicts"])
            if (c["asset"] == id) {
                std::string s = c["winner"].get<std::string>() + " over";
                for (const json& l : c["losers"]) s += " " + l.get<std::string>();
                return s;
            }
        return std::string();
    };

    std::puts("-- 13a: a new-SDK mod's whole copy, then Kiln's changes composed over it: the composed copy is served");
    {
        over(gen1, item, "WHOLE");
        compose(content, item, "+body");
        expect(item, "WHOLE+body", "Kiln's composed copy over a generation-1 mod's");
        r = report();
        e = entry(r, item_id);
        check(layers_text(e) == "new-mod, kiln.content*", "the report serves Kiln's layer over the mod's: " + layers_text(e));
        check(rivals(r, item_id).empty(), "one mod and Kiln's changes in its copy: no conflict listed: " + rivals(r, item_id));
        compose(content, item, "+rows");
        expect(item, "WHOLE+body+rows", "Kiln composes again over its own");
        compose(skills, item, "+skill");
        expect(item, "WHOLE+body+rows+skill", "another service composes over that");
        compose(content, item, "+late");
        expect(item, "WHOLE+body+rows+skill+late", "and the first composes over the second's");
        check(rivals(report(), item_id).empty(), "two services' changes in one mod's copy: still no conflict");
    }

    std::puts("-- 13b: a mod's copy put after Kiln composed: the rule between layers as before, and said");
    {
        const std::string had = read(item);
        over(mod_a, item, "OLD-A");
        expect(item, had, "a later old-SDK mod stays beneath");
        check(rivals(report(), item_id) == "new-mod over retex-a", "two mods, Kiln on top: listed between the mods: " + rivals(report(), item_id));
        const size_t from = g_log.size();
        over(newer, item, "NEWER");
        expect(item, "NEWER", "a later new-SDK mod is served (the later of one generation)");
        check(logged(from, "newer-mod", covered) && logged(from, covered, "Kiln (kiln.skills), Kiln (kiln.content)"),
              "and kiln.log says whose changes are not in it");
        check(rivals(report(), item_id).find("kiln.content") != std::string::npos,
              "Kiln's changes covered: listed beneath the winner: " + rivals(report(), item_id));
        op_revert_owner(newer);
        expect(item, had, "that mod gone: the composed copy again");
    }

    std::puts("-- 13c: the mod the copy was composed from goes: the composed copy goes with it");
    {
        const size_t from = g_log.size();
        op_revert_owner(gen1);
        expect(item, "OLD-A", "the removed mod's bytes are not served any more");
        check(logged(from, "22222222-3333-4444-5555-666666666666", gone), "and kiln.log says Kiln's changes are gone until the next start");
        clear();
        expect(item, "GAME-ITEM", "all removed: the game's bytes");
        over(mod_a, item, "OLD-A");
        compose(content, item, "+body");
        expect(item, "OLD-A+body", "composed over an old-SDK mod's (served before this rule too)");
        op_revert_owner(mod_a);
        expect(item, "GAME-ITEM", "that mod removed: the game's bytes, not the removed mod's");
        check(!entry(report(), item_id), "and no layer of Kiln's is left");
        clear();
    }

    std::puts("-- 13i: kiln.log at a removal: one line per operation with the resources and the mods whose changes went, and not too many");
    {
        const auto named = [&](KilnOwner o, const Key& k, const char* mods, uint32_t again) {
            const KilnAssetKey a = ak(k);
            store_composed_by(&a, KilnStr{mods, std::strlen(mods)}, again);
            compose(o, k, "+k");
        };
        for (int i = 0; i < 8; ++i) over(gen1, own_key(1, i), "WHOLE");
        for (int i = 0; i < 6; ++i) named(content, own_key(1, i), i % 2 ? "creature-mod, quest-mod" : "quest-mod, armor-mod", KILN_ASSETS_AGAIN_NEXT_START);
        compose(skills, own_key(1, 0), "+s");  // a second layer of a resource: not counted twice
        named(skills, own_key(1, 7), "tree-mod", KILN_ASSETS_AGAIN_NEXT_WORLD);
        size_t from = g_log.size();
        const size_t start = lines(gone), world = lines("until the next world is loaded");
        op_revert_owner(gen1);
        check(lines(gone) == start + 1 && logged(from, "6 resources are without the changes of quest-mod, armor-mod, creature-mod, Kiln (kiln.skills) " + gone, "and 1 more"),
              "seven copies in six resources: one line, every mod named, five resources and how many more");
        check(lines("until the next world is loaded") == world + 1 && logged(from, "1 resource is without the changes of tree-mod", "e0000001-0000-4000-8000-000000000007"),
              "what the next world makes again is said apart");
        clear();
        g_names[bootpack] = {"", "", 0, false, false, "pack-mod"};  // no rule names "bootpack:<mod>": its hint does
        over(mod_a, own_key(2, 0), "A");
        compose(bootpack, own_key(2, 0), "+quest");
        from = g_log.size();
        op_revert_owner(mod_a);
        check(logged(from, "the changes of pack-mod " + gone, "e0000002-0000-4000-8000-000000000000"), "a pack's own owner: its mod");
        g_names.erase(bootpack);
        for (int i = 1; i < 4; ++i) {
            over(mod_a, own_key(2, i), "A");
            compose(content, own_key(2, i), "+k");
            op_revert_owner(mod_a);
        }
        check(lines(gone) == start + 2 && lines("no more of these lines this start") == 1,
              "five lines in all, then one that no more follow: " + std::to_string(lines(gone)));
        clear();
    }

    std::puts("-- 13j: the copy Kiln read is gone when it puts: never served");
    {
        over(gen1, item, "WHOLE");
        std::string was = data(item);
        std::thread([&] { op_revert_owner(gen1); }).join();
        check(put(content, item, was + "+body", kComposed) == KILN_ERR_UNAVAILABLE, "the mod removed between the read and the put: refused");
        expect(item, "GAME-ITEM", "none of the removed mod's bytes");
        check(!entry(report(), item_id), "and no layer");
        const Key first = own_key(3, 0);  // the only item its key ever had
        over(gen1, first, "WHOLE");
        was = data(first);
        std::thread([&] { op_revert_owner(gen1); }).join();
        check(put(content, first, was + "+body", KILN_ASSET_PUT_OVERRIDE) == KILN_ERR_UNAVAILABLE, "a plain put of what it read too");
        expect(first, "G", "the game's");
        compose(content, first, "+body");
        expect(first, "G+body", "read again: composed over the game's copy");
        clear();
        over(gen1, item, "WHOLE");
        was = data(item);
        std::thread([&] { over(gen1, item, "WHOLE2"); }).join();
        check(put(content, item, was + "+body", kComposed) == KILN_ERR_UNAVAILABLE, "other bytes put between them: refused");
        expect(item, "WHOLE2", "the mod's new copy is served");
        clear();
        over(gen1, item, "WHOLE");
        over(mod_a, item, "OLD-A");
        was = data(item);
        std::thread([&] { op_revert_owner(gen1), over(gen1, item, "WHOLE"); }).join();
        check(put(content, item, was + "+body", kComposed) == KILN_OK, "the mod reloaded with the same bytes between them");
        expect(item, "WHOLE+body", "composed over its copy as it is now");
        const std::string mine = data(item);
        std::thread([&] { over(newer, item, "NEWER"); }).join();
        was = data(item);
        std::thread([&] { op_revert_owner(newer); }).join();
        check(put(content, item, was + "+x", kComposed) == KILN_ERR_UNAVAILABLE, "made from a copy that came and went");
        expect(item, mine, "the changes composed before stay");
        clear();
    }

    std::puts("-- 13k: a mod's copy put after Kiln's changes: said when they are lost, not when it was made from the served one");
    {
        const std::string two = "two mods replace the whole resource";
        size_t from = g_log.size();
        const Key a = own_key(4, 0);
        over(mod_a, a, "A");
        compose(content, a, "+k");
        compose(skills, a, "+s");
        compose(mod_b, a, "+mine", KILN_ASSET_PUT_OVERRIDE);
        expect(a, "A+k+s+mine", "a mod that changes the served copy");
        check(!logged(from, covered, "") && !logged(from, two, ""), "everything is in it: no line");
        expect(a, "A+k+s+mine", "(read again)");
        over(mod_b, a, "B");
        check(logged(from, "retex-b", covered) && logged(from, covered, "Kiln (kiln.content), Kiln (kiln.skills)") && logged(from, two, ""),
              "the same mod's own whole copy, whatever it read before: said");
        from = g_log.size();
        const Key b = own_key(4, 1);  // kiln.worldtables and kiln.surfaces over the game's own copy: a plain override
        compose(content, b, "+tables", KILN_ASSET_PUT_OVERRIDE);
        over(mod_a, b, "A");
        expect(b, "A", "covers a service's plain override");
        check(logged(from, "retex-a", covered), "said too");
        from = g_log.size();
        const Key c = own_key(4, 2);  // an assets.json entry without a "mode"
        compose(content, c, "+k");
        check(put(mod_a, c, "A", 0) == KILN_OK, "a put that names no mode");
        expect(c, "A", "covers Kiln's changes");
        check(logged(from, "retex-a", covered), "and is said");
        clear();
    }

    std::puts("-- 13m: kiln.vfx's reskins (an owner per mod no rule names, the mod named in the put): beside that mod's own copies");
    {
        set_mod_generations([](const std::string& mod) { return mod == "new-fx" ? 1 : 0; });
        const KilnOwner reskin = 111;
        const Key mat = key("88888888-9999-aaaa-bbbb-cccccccccccd", type_hash("keen::RenderMaterialResource", &ok));
        g_game[mat] = {4104, "GAME-MAT"};
        const KilnAssetKey a = ak(mat);
        over(gen1, mat, "WHOLE");
        check(op_vfx_resource_put(reskin, KilnStr{"new-fx", 6}, &a, "RESKIN", 6, KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "a reskin of a new-SDK mod");
        expect(mat, "RESKIN", "drawn over another mod's whole copy that was there first");
        op_revert_owner(reskin);
        expect(mat, "WHOLE", "taken off: the other mod's again");
        set_mod_generations(nullptr);
        clear();
    }

    std::puts("-- 13l: serves: whether the game gets the copy an owner put");
    {
        const KilnAssetKey a = ak(item);
        check(!store_serves(skills, &a), "nothing put");
        over(gen1, item, "TREE");
        compose(skills, item, "+nodes");
        check(store_serves(skills, &a) && !store_serves(gen1, &a), "its composed copy is served, the mod's beneath is not");
        over(newer, item, "TREE2");
        check(!store_serves(skills, &a), "covered by a later mod's");
        op_revert_owner(newer);
        check(store_serves(skills, &a), "that mod gone: served again");
        over(gen1, item, "TREE3");
        check(!store_serves(skills, &a), "gone with the copy it was made from");
        compose(skills, item, "+nodes");
        over(newer, item, "TREE4");
        read(item);  // the covering copy, by this thread
        op_revert_owner(newer);
        check(store_serves(skills, &a), "a covering copy read and gone: its own is served again");
        check(put(skills, item, "TREE3+more", kComposed) == KILN_OK, "and it is built again without a new read");
        expect(item, "TREE3+more", "in its place");
        op_revert_owner(gen1);
        expect(item, "GAME-ITEM", "still gone with the copy it was made from");
        clear();
        // kiln.visuals' hidden regions (body_regions.cpp regions_refresh): over the game's copy, then over a later mod's
        compose(skills, item, "+regions", KILN_ASSET_PUT_OVERRIDE);
        over(newer, item, "HEAD");
        expect(item, "HEAD", "the mod that comes later wins");
        check(!store_serves(skills, &a), "and the service learns it");
        compose(skills, item, "+regions", KILN_ASSET_PUT_OVERRIDE);
        expect(item, "HEAD+regions", "made again in the mod's copy: on top of it");
        check(store_serves(skills, &a), "and served");
        op_revert_owner(newer);
        expect(item, "GAME-ITEM", "that mod gone: its bytes with it");
        clear();
    }

    std::puts("-- 13d: the source put again: the same bytes keep the composed copy, other bytes replace it");
    {
        over(gen1, item, "WHOLE");
        compose(content, item, "+body");
        over(gen1, item, "WHOLE");
        expect(item, "WHOLE+body", "the same bytes again: Kiln's changes stay");
        over(gen1, item, "WHOLE2");
        expect(item, "WHOLE2", "other bytes: the mod's new copy is served");
        check(layers_text(entry(report(), item_id)) == "new-mod*", "and the stale composed copy is gone: " + layers_text(entry(report(), item_id)));
        compose(content, item, "+body");
        check(remove(gen1, item) == KILN_OK, "resource_remove of the source");
        expect(item, "GAME-ITEM", "takes the composed copy along");
        over(gen1, item, "WHOLE");
        compose(content, item, "+body");
        store_remove_layer(gen1, ak(item), item_id);
        expect(item, "GAME-ITEM", "as the Gate's empty override does");
        over(gen1, item, "WHOLE");
        compose(content, item, "+body");
        read(item);  // its own copy, by this thread
        check(remove(content, item) == KILN_OK && put(content, item, "WHOLE+other", kComposed) == KILN_OK, "its own copy read, taken back and put anew");
        expect(item, "WHOLE+other", "over the mod's copy again");
        check(remove(gen1, item) == KILN_OK, "that mod's copy removed");
        expect(item, "GAME-ITEM", "takes it along");
        compose(content, item, "+body");
        read(item);
        check(remove(content, item) == KILN_OK && put(content, item, "GAME-ITEM+other", kComposed) == KILN_OK, "the same over the game's own copy");
        expect(item, "GAME-ITEM+other", "served");
        check(remove(content, item) == KILN_OK && put(skills, item, "GAME-ITEM+other+nodes", kComposed) == KILN_ERR_UNAVAILABLE,
              "another service's copy made in the one taken back is refused");
        expect(item, "GAME-ITEM", "and the game's own is served");
        clear();
    }

    std::puts("-- 13e: composed over the game's own copy: generation 0, as before");
    {
        compose(content, tex, "+body");
        expect(tex, "GAME-TEX+body", "over the game's copy");
        const size_t from = g_log.size();
        over(mod_a, tex, "OLD-A");
        expect(tex, "OLD-A", "a later old-SDK mod is served");
        check(logged(from, "retex-a", covered), "said");
        op_revert_owner(mod_a);
        over(gen1, tex, "WHOLE");
        expect(tex, "WHOLE", "a later new-SDK mod too");
        op_revert_owner(gen1);
        expect(tex, "GAME-TEX+body", "mods removed: Kiln's composed copy of the game's stays");
        clear();
    }

    std::puts("-- 13f: what a composed put is, and is not");
    {
        over(gen1, item, "WHOLE");
        over(content, item, "PLAIN");
        expect(item, "WHOLE", "a plain put by a service that read nothing stays beneath a new-SDK mod's");
        clear();
        over(gen1, item, "WHOLE");  // kiln.worldtables and kiln.surfaces put a plain override of what they read
        compose(content, item, "+tables", KILN_ASSET_PUT_OVERRIDE);
        expect(item, "WHOLE+tables", "a plain put composed over a read is served over the copy read");
        clear();
        over(gen1, item, "WHOLE");
        over(mod_a, item, "OLD-A");
        compose(mod_a, item, "+mine");
        expect(item, "WHOLE", "a mod composing over another's copy keeps its own generation (the rule between mods)");
        clear();
        // a mod puts between Kiln's read and its put: the composed copy stands over its source, not over the later mod
        over(gen1, item, "WHOLE");
        const std::string was = data(item);
        std::thread([&] { over(newer, item, "NEWER"); }).join();
        check(put(content, item, was + "+body", kComposed) == KILN_OK, "composed after another mod's put");
        expect(item, "NEWER", "the later mod is still the one served");
        op_revert_owner(newer);
        expect(item, "WHOLE+body", "without it: the composed copy");
        clear();
        // kiln.skills composes over the copy it read once, and puts again without a new read
        over(gen1, item, "TREE");
        const std::string first = data(item);
        check(put(skills, item, first + "+one", kComposed) == KILN_OK && put(skills, item, first + "+two", kComposed) == KILN_OK, "rebuilt");
        expect(item, "TREE+two", "a rebuild stands where the first one stood");
        over(newer, item, "NEWER");
        check(put(skills, item, first + "+three", kComposed) == KILN_OK, "rebuilt after another mod's put");
        expect(item, "NEWER", "and does not climb over a mod that came after");
        op_revert_owner(newer);
        expect(item, "TREE+three", "without it: the rebuild");
        op_revert_owner(gen1);
        expect(item, "GAME-ITEM", "its source gone: gone");
        clear();
        // a pack's own owner (no rule names it), composed over, then the pack rolled back
        compose(bootpack, item, "+quest");
        compose(content, item, "+body");
        expect(item, "GAME-ITEM+quest+body", "two composed");
        op_revert_owner(bootpack);
        expect(item, "GAME-ITEM", "the first rolled back: what was made over it goes");
        clear();
        // the other way round: what was composed second goes alone; three deep, the root's removal takes them all
        compose(content, item, "+body");
        compose(bootpack, item, "+quest");
        op_revert_owner(bootpack);
        expect(item, "GAME-ITEM+body", "the second rolled back: the first stays");
        clear();
        over(gen1, item, "WHOLE");
        compose(content, item, "+body");
        compose(bootpack, item, "+quest");
        compose(skills, item, "+skill");
        op_revert_owner(gen1);
        expect(item, "GAME-ITEM", "three composed over one mod's copy, the mod removed");
        clear();
    }

    std::puts("-- 13g: an effect's material and a sound's resource (their own paths)");
    {
        const Key mat = key("88888888-9999-aaaa-bbbb-cccccccccccc", type_hash("keen::RenderMaterialResource", &ok));
        const Key vfx = key("99999999-aaaa-bbbb-cccc-dddddddddddd", kVfxType);
        g_game[mat] = {4101, "GAME-MAT"};
        g_game[vfx] = {4102, "GAME-VFX"};
        for (const Key& k : {mat, vfx}) {
            over(gen1, k, "WHOLE");
            compose(content, k, "+kiln");
            expect(k, "WHOLE+kiln", "composed over a mod's copy");
            op_revert_owner(gen1);
            expect(k, g_game[k].bytes, "its source gone: the game's");
            clear();
        }
        const bool content_was = g_fake_content;
        g_fake_content = true;
        const Key snd = key("a0000000-0000-4000-8000-0000000000ff", kSoundType);
        const std::string take = take_bytes(4096, 3);
        g_game[snd] = {4103, sound_resource(::game_hash(take_bytes(64, 9)))};
        KilnContentHash added{};
        check(op_blob_add(gen1, take.data(), take.size(), &added) == KILN_OK, "a new-SDK mod's sound take");
        over(gen1, snd, sound_resource(hk(added)));
        std::string changed = data(snd);
        changed[0] = '\x11';
        check(put(content, snd, changed, kComposed) == KILN_OK, "Kiln's composed copy of the mod's sound");
        check(read(snd) == changed && game_loads(snd) == "played", "is served and plays: " + game_loads(snd));
        clear();
        g_fake_content = content_was;
    }

    std::puts("-- 13h: two mods replace one resource whole: one line, once, and not too many");
    {
        const std::string two = "two mods replace the whole resource", more = "more resources are replaced whole";
        const size_t before = lines(two);
        const Key one = key("b0000000-0000-4000-8000-000000000001", item_type);
        g_game[one] = {4200, "G"};
        size_t from = g_log.size();
        over(mod_a, one, "A");
        compose(content, one, "+k");
        check(lines(two) == before, "one mod and Kiln's composed copy: no line");
        check(put(mod_b, one, "B", 0) == KILN_OK, "an assets.json entry without a \"mode\"");
        check(lines(two) == before + 1 && logged(from, two, "retex-b's layer is served over retex-a's") &&
                  logged(from, "b0000000-0000-4000-8000-000000000001", "the later registration wins"),
              "a second mod's whole copy: one line naming the resource, the served mod and the other");
        over(gen1, one, "C");
        over(mod_b, one, "B2");
        check(lines(two) == before + 1, "once per resource and start");
        clear();
        // the start's way: both are put before the game's resources are up; with kiln.types the resource's name
        static KilnTypesApi names{};
        static FakeNamed named;
        const void* types_was = g_fake_types;
        g_fake_types = named.api(&names);
        const Key early = key("b0000000-0000-4000-8000-000000000003", kFakeNamedType);
        std::string body(8, '\0');
        const int32_t rel = 8;
        const uint32_t len = 8;
        std::memcpy(body.data(), &rel, 4);
        std::memcpy(body.data() + 4, &len, 4);
        g_game[early] = {4202, "G"};
        g_S = 0;
        from = g_log.size();
        over(gen1, early, body + "Villager");
        over(mod_a, early, body + "Villagor");
        check(lines(two) == before + 1, "pending: nothing said yet");
        g_S = 1;
        on_resource_system_ready(1);
        check(logged(from, "new-mod's layer is served over retex-a's", "new-SDK layer sits above"),
              "said at the start, the new-SDK mod named as served");
        check(logged(from, two, "\"Villager\""), "with the resource's name when it has one");
        g_fake_types = types_was;
        clear();
        // 40 more at a start: 5 keys are named already
        g_S = 0;
        for (int i = 0; i < 40; ++i) {
            char g[40];
            std::snprintf(g, sizeof g, "c0000000-0000-4000-8000-%012d", i);
            const Key k = key(g, item_type);
            g_game[k] = {static_cast<uint32_t>(4300 + i), "G"};
            put(mod_a, k, "A", KILN_ASSET_PUT_OVERRIDE);
            put(mod_b, k, "B", KILN_ASSET_PUT_OVERRIDE);
        }
        g_S = 1;
        from = g_log.size();
        on_resource_system_ready(1);
        check(lines(two) == 5 && logged(from, more, "Registry Conflicts"), "5 lines in all, then one that there are more: " + std::to_string(lines(two)));
        const Key late = key("c0000000-0000-4000-8000-000000000099", item_type);
        g_game[late] = {4399, "G"};
        over(mod_a, late, "A");
        over(mod_b, late, "B");
        check(lines(two) == 5 && lines(more) == 1, "a later one adds no line: " + std::to_string(lines(more)));
        for (int i = 0; i < 3; ++i) {
            compose(content, own_key(5, i), "+k");
            over(mod_a, own_key(5, i), "A");
        }
        check(lines(covered) == 5 && lines("replaced whole after changes were made in them") == 1,
              "changes a mod's copy covers: five lines in all, then one that no more follow: " + std::to_string(lines(covered)));
        clear();
    }

    std::puts("-- 11: cost (nothing per step: the registry is built when it is read, and kept until a layer changes)");
    {
        const uint32_t perf_type = 0x51515151u;
        for (int i = 0; i < 10000; ++i) {
            char g[40];
            std::snprintf(g, sizeof g, "99999999-0000-0000-0000-%012d", i);
            put(i % 2 ? mod_a : mod_b, key(g, perf_type), "P", KILN_ASSET_PUT_NEW);
        }
        const auto c0 = std::chrono::steady_clock::now();
        const std::string cold = store_registry_entry("retex-b:resource.51515151/99999999-0000-0000-0000-000000000002");
        const auto c1 = std::chrono::steady_clock::now();
        std::printf("COST 10,000 layers: one entry with no kept build (a Gate read after a change) %.3f ms\n",
                    std::chrono::duration<double, std::milli>(c1 - c0).count());
        check(!cold.empty() && json::parse(cold)["layers"].size() == 1, "one entry is built alone when no build is kept");
        const auto t0 = std::chrono::steady_clock::now();
        const std::string big = store_registry_json();
        const auto t1 = std::chrono::steady_clock::now();
        const std::string again = store_registry_entry("retex-a:resource.51515151/99999999-0000-0000-0000-000000000001");
        const auto t2 = std::chrono::steady_clock::now();
        const double build_ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        const double cached_ms = std::chrono::duration<double, std::milli>(t2 - t1).count();
        std::printf("COST 10,000 layers: build and report %.1f ms (%zu bytes), one entry from the kept build %.3f ms\n", build_ms, big.size(), cached_ms);
        check(!again.empty() && json::parse(big)["counts"]["entries"] == 10000, "10,000 entries reported, one read from the kept build");
        // what the start pays: a read of a resource Kiln serves nothing for, and of one it does, by a thread that puts nothing
        const auto reads = [](const Key& k) {
            const KilnAssetKey a = ak(k);
            const void* p = nullptr;
            size_t n = 0;
            const auto from = std::chrono::steady_clock::now();
            for (int i = 0; i < 100000; ++i) op_resource_data(&a, &p, &n);
            return std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - from).count();
        };
        const double game_ms = reads(item), kiln_ms = reads(key("99999999-0000-0000-0000-000000000001", perf_type));
        std::printf("COST 100,000 reads: of the game's own copy %.1f ms, of a copy Kiln serves %.1f ms\n", game_ms, kiln_ms);
        op_revert_owner(mod_a);
        op_revert_owner(mod_b);
    }

    std::puts("-- 14: a pin composed over another owner's copy (kiln.playeranim: the villagers' graph over a mod's)");
    {
        const KilnOwner anim = 111;
        g_names[anim] = {"", "kiln.playeranim", 1, true, true, {}};
        constexpr uint32_t kPin = KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_PIN;
        const auto id = [](int i) { return "game:resource.b5ce8765/e0000006-0000-4000-8000-00000000000" + std::to_string(i); };
        const auto refused = [](KilnOwner o, const Key& k, const std::string& bytes, uint32_t flags, const std::string& a, const std::string& b) {
            const size_t from = g_log.size();
            return put(o, k, bytes, flags) == KILN_ERR_UNAVAILABLE && logged(from, a, b);
        };
        const Key one = own_key(6, 0);
        over(gen1, one, "WHOLE");
        compose(anim, one, "+moves", kPin);
        expect(one, "WHOLE+moves", "made from the served copy: taken, and served");
        r = report();
        check(layers_text(entry(r, id(0))) == "new-mod, kiln.playeranim*" && rivals(r, id(0)).empty(),
              "one mod and Kiln's merge in its copy: both layers named, no conflict listed: " + rivals(r, id(0)));
        check(refused(newer, one, "NEWER", KILN_ASSET_PUT_OVERRIDE, "pinned for this process", "") && refused(anim, one, "AGAIN", kPin, "pinned for this process", ""),
              "pinned: no later put of anyone's");
        op_revert_owner(gen1);
        op_revert_owner(anim);
        expect(one, "WHOLE+moves", "the mod goes, the service too: what is pinned stays served");
        const Key two = own_key(6, 1);
        over(gen1, two, "WHOLE");
        over(mod_a, two, "OLD-A");
        compose(content, two, "+patch");
        compose(anim, two, "+moves", kPin);
        expect(two, "WHOLE+patch+moves", "two mods, and Kiln's own changes in the served copy: over all of them");
        check(rivals(report(), id(1)) == "new-mod over retex-a", "listed between the two mods: " + rivals(report(), id(1)));
        clear();
        expect(two, "WHOLE+patch+moves", "and it stays when all of them go");
        const Key blind = own_key(6, 2);
        data(blind);
        std::thread([&] { over(gen1, blind, "WHOLE"); }).join();
        check(refused(anim, blind, "G+moves", kPin, "pin refused", "has an item of that key"), "made from the game's own copy, a mod's came meanwhile: refused");
        expect(blind, "WHOLE", "the mod's copy stays served");
        const Key late = own_key(6, 3);
        over(gen1, late, "WHOLE");
        const std::string was = data(late);
        std::thread([&] { over(newer, late, "NEWER"); }).join();
        check(refused(anim, late, was + "+moves", kPin, "pin refused", "not made from the copy served now"), "another mod's copy is served meanwhile: refused");
        expect(late, "NEWER", "nothing is added");
        compose(anim, late, "+moves", kPin);
        expect(late, "NEWER+moves", "read again: taken");
        const Key mods_own = own_key(6, 4);
        over(gen1, mods_own, "WHOLE");
        const std::string theirs = data(mods_own);
        check(refused(mod_a, mods_own, theirs + "+mine", kPin, "pin refused", "has an item of that key"), "only for Kiln's own services");
        const Key skipped = own_key(6, 5);
        check(put(gen1, skipped, "NEW", KILN_ASSET_PUT_NEW) == KILN_OK, "a \"new\" resource of a key the game has: the game does not take it");
        compose(anim, skipped, "+moves", kPin);
        expect(skipped, "G+moves", "and it refuses no pin");
        clear();
    }

    if (g_fail)
        for (const std::string& l : g_log)
            if (l.find("whole") != std::string::npos || l.find("without the changes") != std::string::npos) std::printf("kiln.log: %s\n", l.c_str());
    std::printf("%d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
