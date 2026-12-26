// SPDX-License-Identifier: MIT
// Real compile failures at the per-mod boundary; reuse the synthetic resource store, not the fake compiler.
#define main memory_regression_main
#include "quest_layout_fixture.h"
#include "bootpack_memory_test.cpp"
#undef main
#include "body_fixture.h"
#include <set>

namespace {
ModInput knowledge_mod(const char* id) {
    ModInput mod;
    mod.id = id;
    mod.documents = {ojson{{"knowledge", {{"seen", {{"scope", "both"}}}}}}};
    return mod;
}
// resource_data sees the last layer of a template. The quest author only asks for a clone.
// Combat, if present, came from another mod's earlier patch. Opaque payloads must survive intact.
void quest_clone_keeps_served_components() {
    Guid source;
    CHECK(parse_guid("12345678-1234-5678-9234-123456789abc", &source));
    for (bool patched : {false, true}) {
        Store store;
        store.layers.push_back({50, source, kTypeTemplate, body_fixture::fisher()});
        if (patched)
            store.layers.push_back({51, source, kTypeTemplate,
                body_fixture::fisher({{"Enemy01BehaviorState", 16}, {"Health", 8}})});
        const Bytes served = store.layers.back().bytes;
        ModInput mod = knowledge_mod("village");
        mod.documents.push_back(ojson::parse(R"({"npcs":{"helper":{"template":"12345678-1234-5678-9234-123456789abc","clone":true}}})"));
        const auto result = bootpack::build({mod}, store.backend());
        CHECK(!result.stopped && result.errors.empty() && result.applied.size() == 1);
        const auto clone = derive_guid(mod.id, "npc", "helper");
        const auto it = std::find_if(store.layers.begin(), store.layers.end(), [&](const Store::Layer& l) {
            return l.type == kTypeTemplate && l.guid == clone;
        });
        CHECK(it != store.layers.end() && clone != source);
        if (it == store.layers.end()) continue;
        CHECK(body_fixture::component(it->bytes, "ActiveNpcState") != 0);
        for (const auto& [name, size] : {std::pair{"Enemy01BehaviorState", 16u}, std::pair{"Health", 8u}}) {
            const size_t from = body_fixture::component(served, name), to = body_fixture::component(it->bytes, name);
            CHECK((to != 0) == patched);
            if (patched) CHECK(from && to && from + size <= served.size() && to + size <= it->bytes.size() &&
                               !std::memcmp(served.data() + from, it->bytes.data() + to, size));
        }
        CHECK(store.layers[patched ? 1 : 0].bytes == served);
    }
}
// Quests.DefineNpcCopies exports plain non-roster clones. Each one must have
// its own command identity even though the game supplied the very same body.
void villager_copies_have_independent_ids() {
    Guid source;
    CHECK(parse_guid("12345678-1234-5678-9234-123456789abc", &source));
    // Increasing capacity must preserve old identities even if a combat mod now supplies the body.
    std::set<uint32_t> first;
    for (int count : {3, 5}) {
        Store store;
        const auto body = count == 3 ? body_fixture::fisher()
                                    : body_fixture::fisher({{"Enemy01BehaviorState", 16}, {"Health", 8}});
        store.layers.push_back({50, source, kTypeTemplate, body});
        auto mod = knowledge_mod("village");
        ojson npcs = ojson::object();
        for (int i = 0; i < count; ++i) {
            const auto key = "dock_copy_" + std::to_string(i);
            const auto id = derive_guid(mod.id, "npc", key);
            npcs[key] = {{"template", guid_text(source)},
                         {"clone", {{"guid", guid_text(id)}, {"name", "Kiln_village_" + key + "_98765432"}}}};
        }
        mod.documents.push_back({{"npcs", npcs}});
        const auto result = bootpack::build({mod}, store.backend());
        CHECK(!result.stopped && result.errors.empty() && result.applied.size() == 1);
        std::set<uint32_t> ids;
        for (int i = 0; i < count; ++i) {
            const auto id = derive_guid(mod.id, "npc", "dock_copy_" + std::to_string(i));
            const auto it = std::find_if(store.layers.begin(), store.layers.end(), [&](const Store::Layer& layer) {
                return layer.type == kTypeTemplate && layer.guid == id;
            });
            CHECK(it != store.layers.end());
            if (it == store.layers.end()) continue;
            const size_t active = body_fixture::component(it->bytes, "ActiveNpcState");
            CHECK(active && active + 4 <= it->bytes.size());
            if (!active || active + 4 > it->bytes.size()) continue;
            CHECK((body_fixture::component(it->bytes, "Enemy01BehaviorState") != 0) == (count == 5));
            const uint32_t npc = body_fixture::get32(it->bytes, active);
            CHECK(npc == fnv(id) && npc != fnv(source) && ids.insert(npc).second);
            if (count == 5 && i < 3) CHECK(first.count(npc) == 1);
        }
        CHECK(ids.size() == static_cast<size_t>(count) && store.layers.front().bytes == body);
        CHECK(std::none_of(store.layers.begin(), store.layers.end(), [](const auto& layer) { return layer.type == kTypeNpcs; }));
        if (count == 3) first = ids;
    }

    // A non-villager source must fail for its mod alone. Change just the component header in the fixture.
    Store bad_store;
    Bytes stripped = body_fixture::fisher();
    const auto headers = 16 + body_fixture::get32(stripped, 16);
    for (uint32_t i = 0; i < body_fixture::get32(stripped, 20); ++i) {
        const auto header = headers + i * 12;
        if (body_fixture::get32(stripped, header) == kCompActiveNpc)
            body_fixture::put32(stripped, header, body_fixture::hash("keen::ecs::Unrelated"));
    }
    CHECK(!body_fixture::component(stripped, "ActiveNpcState"));
    bad_store.layers.push_back({50, source, kTypeTemplate, stripped});
    auto bad_mod = knowledge_mod("bad-copies");
    const auto bad_id = derive_guid(bad_mod.id, "npc", "dock_copy_0");
    const ojson clone = {{"guid", guid_text(bad_id)}, {"name", "Kiln_bad-copies_dock_copy_0_11111111"}};
    bad_mod.documents.push_back({{"npcs", {{"dock_copy_0", {{"template", guid_text(source)}, {"clone", clone}}}}}});
    auto good_mod = knowledge_mod("good-after");
    const auto bad_result = bootpack::build({bad_mod, good_mod}, bad_store.backend());
    CHECK(!bad_result.stopped && bad_result.applied.size() == 1 && bad_result.applied[0].mod == "good-after");
    CHECK(!bad_result.errors.empty() && bad_result.errors[0].find("ActiveNpcState") != std::string::npos);
    CHECK(std::none_of(bad_store.layers.begin(), bad_store.layers.end(), [&](const Store::Layer& l) { return l.guid == bad_id; }));
}

void combat_is_applied_to_the_selected_block_alone() {
    Guid source;
    CHECK(parse_guid("e7666cd3-e530-4f9d-9586-519e4ab969dc", &source));
    for (bool refuse : {false, true}) {
        Store store;
        const Bytes civilian = body_fixture::fisher();
        store.layers.push_back({50, source, kTypeTemplate, civilian});
        auto backend = store.backend();
        int calls = 0;
        backend.game.combat = [&](const std::string& id, const Guid& base, const uint8_t* data, size_t len, Bytes* copy, std::string* why) {
            ++calls;
            CHECK(base == source && len == civilian.size() && !std::memcmp(data, civilian.data(), len));
            if (id != "village:watch") return true;
            if (refuse) return *why = "the combat patch failed", false;
            *copy = body_fixture::fisher({{"Enemy01BehaviorState", 16}, {"Health", 8}});
            return true;
        };
        auto mod = knowledge_mod("village");
        mod.block_clones = {"watch", "other"};
        for (const auto* name : {"watch", "other", "quest"})
            mod.documents.push_back({{"npcs", {{name, {{"template", guid_text(source)}, {"clone", true}}}}}});
        const auto result = bootpack::build({mod}, backend);
        CHECK(!result.stopped && store.layers[0].bytes == civilian);
        if (refuse) {
            CHECK(result.applied.empty() && store.layers.size() == 1 && !result.errors.empty());
            continue;
        }
        CHECK(calls == 2 && result.applied.size() == 1);
        for (const auto* name : {"watch", "other", "quest"}) {
            const auto it = std::find_if(store.layers.begin(), store.layers.end(), [&](const Store::Layer& l) {
                return l.type == kTypeTemplate && l.guid == derive_guid("village", "npc", name);
            });
            CHECK(it != store.layers.end());
            if (it == store.layers.end()) continue;
            CHECK(body_fixture::component(it->bytes, "ActiveNpcState"));
            for (const auto* component : {"Enemy01BehaviorState", "Health"})
                CHECK((body_fixture::component(it->bytes, component) != 0) == (std::string(name) == "watch"));
        }
    }
}
void missing_template_refuses_only_its_mod() {
    Store store;
    const auto backend = store.backend();
    auto first = knowledge_mod("a-good");
    auto missing = knowledge_mod("b-missing");
    missing.documents.push_back(ojson::parse(R"({"npcs":{"helper":{"template":"12345678-1234-5678-9234-123456789abc","clone":true}}})"));
    auto after = knowledge_mod("c-after");
    const auto result = bootpack::build({first, missing, after}, backend);
    CHECK(!result.stopped);
    CHECK(result.applied.size() == 2);
    std::vector<std::string> committed;
    for (const auto& applied : result.applied) committed.push_back(applied.mod);
    CHECK(committed == (std::vector<std::string>{"a-good", "c-after"}));
    CHECK(result.errors.size() == 1);
    if (!result.errors.empty()) {
        CHECK(result.errors.front().find("b-missing") != std::string::npos);
        CHECK(result.errors.front().find("template 12345678-1234-5678-9234-123456789abc") != std::string::npos);
    }
    CHECK(store.layers.size() == 2);
    if (!store.layers.empty()) {
        const auto& bytes = store.layers.back().bytes;
        for (const auto* id : {"a-good", "c-after"})
            CHECK(knowledge_find(bytes.data(), bytes.size(), false, derive_id(id, "know", "seen")) != nullptr);
        CHECK(knowledge_find(bytes.data(), bytes.size(), false, derive_id("b-missing", "know", "seen")) == nullptr);
    }
}
void shared_reads_still_stop_everything() {
    for (const auto& [type, resource] : {std::pair{kTypeKnowledge, kGuidKnowledge},
                                      std::pair{kTypeJournal, kGuidJournal}, std::pair{kTypeNpcs, kGuidNpcs}}) {
        Store store;
        auto backend = store.backend();
        const auto read = backend.game.read;
        backend.game.read = [=](const Guid& guid, uint32_t requested, const uint8_t** p, size_t* n) {
            return requested != type && read(guid, requested, p, n);
        };
        auto mod = knowledge_mod("shared");
        if (type == kTypeJournal)
            mod.documents.push_back(ojson::parse(R"({"quests":{"q":{"name":"Quest","steps":[{"id":"s","text":"Step"}]}}})"));
        if (type == kTypeNpcs)
            mod.documents.push_back(ojson::parse(R"({"npcs":{"helper":{"template":"12345678-1234-5678-9234-123456789abc","clone":true,"roster":{}}}})"));
        const auto result = bootpack::build({mod, knowledge_mod("after-shared")}, backend);
        CHECK(result.stopped);
        CHECK(result.stopped_mods == (std::vector<std::string>{"shared"}));
        CHECK(result.reason.find(resource) != std::string::npos);
        CHECK(result.applied.empty() && store.layers.empty() && store.next_owner == 0);
    }
}
void villager_own_workshop_edits_roster_label_and_crafting_interaction() {
    Guid source, npcs_guid;
    CHECK(parse_guid("e7666cd3-e530-4f9d-9586-519e4ab969dc", &source));
    CHECK(parse_guid(kGuidNpcs, &npcs_guid));
    const Layout& L = layout();
    // Synthetic NpcCollection with one base entry (Fisher, workshopId 0xc4acc104, workshopLabel 0xdeadbeef).
    Bytes npc_col(8 + L.npc_size, 0);
    put32(npc_col, L.npcs_array, 8 - L.npcs_array);
    put32(npc_col, L.npcs_array + L.blob_count, 1);
    put32(npc_col, 8 + L.npc_id, fnv(source));
    put32(npc_col, 8 + L.npc_workshop, 0xc4acc104u);
    put32(npc_col, 8 + L.npc_workshop_label, 0xdeadbeefu);

    for (bool has_crafting : {false, true}) {
        Store store;
        store.layers.push_back({50, npcs_guid, kTypeNpcs, npc_col});
        Bytes fisher = has_crafting ? body_fixture::fisher({{"Crafting", 24}, {"CraftingInteraction", 32}})
                                    : body_fixture::fisher({{"CraftingInteraction", 32}});
        store.layers.push_back({50, source, kTypeTemplate, fisher});

        std::map<uint32_t, std::string> texts;
        auto backend = store.backend();
        backend.text = [&](uint64_t, const TextOut& tx, std::string*) {
            texts[tx.tag] = tx.json;
            return true;
        };

        const Guid ws1 = derive_guid("bakery", "npc-workshop", "baker");
        const Guid ws2 = derive_guid("smithy", "npc-workshop", "tinker");

        ModInput mod1 = knowledge_mod("bakery");
        mod1.documents.push_back({{"npcs", {{"baker", {
            {"template", guid_text(source)}, {"clone", true}, {"names", {{"en", "Bram"}}},
            {"roster", {{"workshop", "workshop:" + guid_text(ws1)}, {"workshopLabel", {{"en", "Baker"}, {"de", "Bäcker"}}}}},
        }}}}});
        ModInput mod2 = knowledge_mod("smithy");
        mod2.documents.push_back({{"npcs", {{"tinker", {
            {"template", guid_text(source)}, {"clone", true}, {"names", {{"en", "Gilda"}}},
            {"roster", {{"workshop", "workshop:" + guid_text(ws2)}}},
        }}}}});
        ModInput mod3 = knowledge_mod("legacy");
        mod3.documents.push_back({{"npcs", {{"forgehand", {
            {"template", guid_text(source)}, {"clone", true}, {"names", {{"en", "Orin"}}},
            {"roster", {{"workshop", "0x8dca2c49"}}},
        }}}}});

        const auto result = bootpack::build({mod1, mod2, mod3}, backend);
        CHECK(!result.stopped && result.errors.empty() && result.applied.size() == 3);

        // Check final NpcCollection has all three entries with exact workshopId and workshopLabel.
        const auto npcs_it = std::find_if(store.layers.rbegin(), store.layers.rend(), [](const Store::Layer& l) {
            return l.type == kTypeNpcs;
        });
        CHECK(npcs_it != store.layers.rend());
        if (npcs_it == store.layers.rend()) continue;
        const Bytes& nb = npcs_it->bytes;

        const Guid g1 = derive_guid("bakery", "npc", "baker");
        const Guid g2 = derive_guid("smithy", "npc", "tinker");
        const Guid g3 = derive_guid("legacy", "npc", "forgehand");
        const uint8_t* base_before = npc_find(npc_col.data(), npc_col.size(), fnv(source));
        const uint8_t* base_after = npc_find(nb.data(), nb.size(), fnv(source));
        const uint8_t* r1 = npc_find(nb.data(), nb.size(), fnv(g1));
        const uint8_t* r2 = npc_find(nb.data(), nb.size(), fnv(g2));
        const uint8_t* r3 = npc_find(nb.data(), nb.size(), fnv(g3));
        CHECK(base_before && base_after && r1 && r2 && r3);
        if (!base_before || !base_after || !r1 || !r2 || !r3) continue;

        auto rd32 = [](const uint8_t* p) { uint32_t v; std::memcpy(&v, p, 4); return v; };
        // Base Fisher entry stays byte-for-byte unchanged (workshop, profession label, name, item).
        CHECK(std::memcmp(base_after, base_before, L.npc_size) == 0);
        const uint32_t baker_label = fnv(derive_guid("bakery", "npcworkshoplabel", "baker"));
        const uint32_t gilda_name = fnv(derive_guid("smithy", "npcname", "tinker"));
        CHECK(rd32(r1 + L.npc_workshop) == fnv(ws1) && rd32(r1 + L.npc_workshop_label) == baker_label);
        CHECK(texts.count(baker_label) == 1 && texts[baker_label].find("Baker") != std::string::npos &&
              texts[baker_label].find("Bäcker") != std::string::npos);
        // Own workshop without workshopLabel falls back to villager's own name tag, never Fisher's label.
        CHECK(rd32(r2 + L.npc_workshop) == fnv(ws2) && rd32(r2 + L.npc_workshop_label) == gilda_name);
        // Legacy 0x... workshop keeps Fisher's label and updates workshopId.
        CHECK(rd32(r3 + L.npc_workshop) == 0x8dca2c49u && rd32(r3 + L.npc_workshop_label) == 0xdeadbeefu);
        // Base Fisher template itself is never overwritten by any cloned NPC layer.
        const auto base_tpl = std::find_if(store.layers.rbegin(), store.layers.rend(), [&](const Store::Layer& l) {
            return l.type == kTypeTemplate && l.guid == source;
        });
        CHECK(base_tpl != store.layers.rend() && base_tpl->bytes == fisher);

        // Check CraftingInteraction (and Crafting when present) on each cloned template.
        auto check_tpl = [&](const Guid& tpl_guid, uint32_t want_wid, const Guid* want_ref) {
            const auto it = std::find_if(store.layers.rbegin(), store.layers.rend(), [&](const Store::Layer& l) {
                return l.type == kTypeTemplate && l.guid == tpl_guid;
            });
            CHECK(it != store.layers.rend());
            if (it == store.layers.rend()) return;
            const size_t ci = body_fixture::component(it->bytes, "CraftingInteraction");
            CHECK(ci != 0 && body_fixture::get32(it->bytes, ci + L.craft_interact_workshop_id) == want_wid);
            if (ci && want_ref)
                CHECK(std::memcmp(it->bytes.data() + ci + L.craft_interact_workshop, want_ref->b, 16) == 0);
            if (has_crafting) {
                const size_t cr = body_fixture::component(it->bytes, "Crafting");
                CHECK(cr != 0 && body_fixture::get32(it->bytes, cr + L.craft_workshop_id) == want_wid);
                if (cr && want_ref)
                    CHECK(std::memcmp(it->bytes.data() + cr + L.craft_workshop, want_ref->b, 16) == 0);
            }
        };
        check_tpl(g1, fnv(ws1), &ws1);
        check_tpl(g2, fnv(ws2), &ws2);
        check_tpl(g3, 0x8dca2c49u, nullptr);
    }
}

void guides_compile_on_client_and_server_and_roll_back() {
    const Layout& L = layout();
    const UiBundleLayout& U = ui_bundle_layout();
    Guid journal_guid, ui_guid, vanilla_cat;
    CHECK(parse_guid(kGuidJournal, &journal_guid));
    CHECK(parse_guid(kGuidUiBundle, &ui_guid));
    CHECK(parse_guid("aaaaaaaa-0000-4000-8000-000000000001", &vanilla_cat));

    Bytes base_journal(L.journal_size);
    Bytes base_ui(U.bundle_size);
    array(base_ui, U.lore_categories, U.category_size, 1);
    std::memcpy(base_ui.data() + base_ui.size() - U.category_size + U.category_name, vanilla_cat.b, 16);

    for (bool client : {false, true}) {
        Store store;
        store.layers.push_back({50, journal_guid, kTypeJournal, base_journal});
        if (client) store.layers.push_back({50, ui_guid, kTypeUiBundle, base_ui});
        std::map<uint32_t, std::string> texts;
        auto backend = store.backend();
        backend.text = [&](uint64_t, const TextOut& tx, std::string*) { texts[tx.tag] = tx.json; return true; };

        // Mod 1: tutorial from the start (no knowledge objects needed!) + lore guide in a custom category unlocked by code
        ModInput m1;
        m1.id = "almanac";
        m1.documents = {ojson::parse(R"({
            "guides": {
                "getting_started": {
                    "title": {"en": "Getting Started", "de": "Erste Schritte"},
                    "kind": "tutorial",
                    "priority": 90,
                    "unlock": "start",
                    "pages": [
                        {"id": "intro", "title": {"en": "Welcome", "de": "Willkommen"}, "text": "Page 1 body", "itemIcon": "0x11223344"},
                        {"id": "controls", "text": "Page 2 body"}
                    ]
                },
                "field_notes": {
                    "title": "Field Notes",
                    "kind": "lore",
                    "category": {"id": "expedition", "title": {"en": "Expedition", "de": "Expedition DE"}},
                    "priority": 70,
                    "unlock": "code",
                    "scope": "player",
                    "pages": [
                        {"id": "camp", "title": "Camp One", "text": "We made camp."},
                        {"id": "ruins", "title": "The Ruins", "text": "Found a gate.", "unlock": "code"}
                    ]
                },
                "second_note": {
                    "title": "Second Note",
                    "kind": "lore",
                    "category": "expedition",
                    "unlock": "start",
                    "pages": [{"id": "only", "text": "Shared category works."}]
                }
            }
        })")};
        // Mod 2: broken guide (empty pages) must fail alone without hurting mod 1
        ModInput m2;
        m2.id = "broken-guide";
        m2.documents = {ojson::parse(R"({"guides":{"empty":{"title":"Oops","pages":[]}}})")};

        const auto res = bootpack::build({m1, m2}, backend);
        CHECK(!res.stopped && res.guides == 3 && res.applied.size() == 1 && res.applied[0].mod == "almanac");
        CHECK(res.errors.size() == 1 && res.errors[0].find("broken-guide") != std::string::npos);

        // Verify manifest guides section
        const auto& mmods = res.manifest["mods"];
        CHECK(mmods.size() == 2 && mmods[0]["ok"] == true && mmods[0]["guides"].size() == 3);
        const auto& mg = mmods[0]["guides"];
        // doc_guides is a std::map, so manifest guides are emitted in sorted id order: field_notes, getting_started, second_note
        CHECK(mg[0]["fullId"] == "almanac:field_notes" && mg[0]["kind"] == "lore" && mg[0]["unlock"] == "code");
        CHECK(mg[0]["pages"][1]["unlock"] == "code" && mg[0]["pages"][1]["unlockId"] != "0x00000000");
        CHECK(mg[1]["fullId"] == "almanac:getting_started" && mg[1]["kind"] == "tutorial" && mg[1]["unlock"] == "start");
        CHECK(mg[0]["categoryId"] == mg[2]["categoryId"] && mg[0]["categoryId"] != "0x00000000");

        // Verify JournalRegistryResource has all 3 collections
        const auto jit = std::find_if(store.layers.rbegin(), store.layers.rend(), [](const Store::Layer& l) { return l.type == kTypeJournal; });
        CHECK(jit != store.layers.rend());
        if (jit != store.layers.rend()) {
            uint32_t col_cnt = 0;
            std::memcpy(&col_cnt, jit->bytes.data() + L.journal_collections + L.blob_count, 4);
            CHECK(col_cnt == 3);
        }
        // Verify GameKnowledgeResource received the 2 code-unlock Bool objects (guide + per-page)
        const auto kit = std::find_if(store.layers.rbegin(), store.layers.rend(), [](const Store::Layer& l) { return l.type == kTypeKnowledge; });
        CHECK(kit != store.layers.rend());
        if (kit != store.layers.rend()) {
            CHECK(knowledge_find(kit->bytes.data(), kit->bytes.size(), true, derive_id("almanac", "know", "g.field_notes.unlock")) != nullptr);
            CHECK(knowledge_find(kit->bytes.data(), kit->bytes.size(), true, derive_id("almanac", "know", "g.field_notes.ruins.unlock")) != nullptr);
        }
        // Client publishes FbUiBundle with 1 added category (deduped across field_notes + second_note); server skips FbUiBundle cleanly.
        const auto ui_count = std::count_if(store.layers.begin(), store.layers.end(), [](const Store::Layer& l) { return l.type == kTypeUiBundle; });
        CHECK(ui_count == (client ? 2 : 0));
        if (client) {
            const auto uit = std::find_if(store.layers.rbegin(), store.layers.rend(), [](const Store::Layer& l) { return l.type == kTypeUiBundle; });
            uint32_t cat_cnt = 0;
            std::memcpy(&cat_cnt, uit->bytes.data() + U.lore_categories + U.blob_count, 4);
            CHECK(cat_cnt == 2);  // 1 vanilla + 1 custom "expedition"
        }
        // Localized texts registered for category and guide title
        const uint32_t cat_tag = fnv(derive_guid("almanac", "guidecat", "expedition"));
        CHECK(texts.count(cat_tag) == 1 && texts[cat_tag].find("Expedition DE") != std::string::npos);

        // Withdraw rolls back JournalRegistryResource, GameKnowledgeResource, and client FbUiBundle cleanly.
        std::string why;
        CHECK(bootpack::withdraw(res.applied[0], backend, &why));
        CHECK(store.layers.size() == (client ? 2u : 1u));
    }
}
// What an author may write in more than one way, and what is no reason to leave the mod's journal out (dedicated server).
void guides_name_categories_and_icons() {
    Guid journal;
    CHECK(parse_guid(kGuidJournal, &journal));
    Store store;
    store.layers.push_back({50, journal, kTypeJournal, Bytes(layout().journal_size)});
    auto backend = store.backend();
    backend.text = [&](uint64_t, const TextOut&, std::string*) { return true; };
    ModInput m;
    m.id = "almanac";
    m.documents = {ojson::parse(R"({"guides": {
        "a": {"title": "A", "kind": "lore", "category": {"id": "own"}, "pages": [{"id": "p", "text": "x", "itemIcon": "Material_Wood"}]},
        "b": {"title": "B", "kind": "lore", "category": {"id": "own", "title": "Own"}, "pages": [{"id": "p", "text": "x", "itemIcon": "other:gem"}]},
        "c": {"title": "C", "kind": "lore", "category": {"id": "0x0e0bc447"}, "pages": [{"id": "p", "text": "x", "itemIcon": "item:gem"}]}
    }})")};
    const auto res = bootpack::build({m}, backend);
    CHECK(res.errors.empty() && res.guides == 3 && res.applied.size() == 1);
    if (res.guides != 3) return;
    const auto& mg = res.manifest["mods"][0]["guides"];
    char own[16];
    std::snprintf(own, sizeof own, "0x%08x", derive_id("almanac", "guidecat", "own"));
    CHECK(mg[0]["categoryId"] == own && mg[1]["categoryId"] == own && mg[2]["categoryId"] == "0x0e0bc447");
    const auto said = std::count_if(res.warnings.begin(), res.warnings.end(), [](const std::string& w) { return w.find("Material_Wood") != std::string::npos && w.find("no picture") != std::string::npos; });
    CHECK(said == 1);
}
// Kiln.Quests refuses these guides, so the boot build does too: else the journal has an entry no code can name.
void guides_csharp_refuses_are_refused() {
    Guid journal;
    CHECK(parse_guid(kGuidJournal, &journal));
    for (const char* guide : {R"({"title": " ", "pages": [{"id": "p", "text": "x"}]})", R"({"title": "A", "pages": [{"id": "p", "text": {"en": "x", "de": "\n"}}]})",
                              R"({"title": "A", "priority": 3000000000, "pages": [{"id": "p", "text": "x"}]})"}) {
        Store store;
        store.layers.push_back({50, journal, kTypeJournal, Bytes(layout().journal_size)});
        auto backend = store.backend();
        backend.text = [&](uint64_t, const TextOut&, std::string*) { return true; };
        ModInput m;
        m.id = "almanac";
        m.documents = {ojson{{"guides", {{"a", ojson::parse(guide)}}}}};
        const auto res = bootpack::build({m}, backend);
        CHECK(!res.errors.empty() && res.guides == 0);
    }
}
}
int main() {
    quest_fixture::use();  // the game's quest layouts, as every supported build has them
    quest_clone_keeps_served_components();
    villager_copies_have_independent_ids();
    combat_is_applied_to_the_selected_block_alone();
    missing_template_refuses_only_its_mod();
    shared_reads_still_stop_everything();
    villager_own_workshop_edits_roster_label_and_crafting_interaction();
    guides_compile_on_client_and_server_and_roll_back();
    guides_name_categories_and_icons();
    guides_csharp_refuses_are_refused();
    std::printf("bootpack compile: %d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
