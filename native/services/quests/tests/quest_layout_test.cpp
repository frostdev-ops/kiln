// SPDX-License-Identifier: MIT
// The game's quest layouts by name (since 0.2.0-dev.32.15, pr-s5-quests): resolve_layout turns off only the parts a
// missing or changed name feeds, with the reason; the builders and readers refuse with that reason, never guess; the
// game's enum numbers are written by name. Synthetic resources only.
#include "quest_layout_fixture.h"

#include <algorithm>
#include <cstdio>
#include <cstring>
#include <functional>
#include <string>
#include <tuple>
#include <vector>

namespace {
using namespace kiln::qb;
int checks = 0, failures = 0;
#define CHECK(value) do { ++checks; if (!(value)) { ++failures; std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #value); } } while (0)
constexpr uint32_t kAll = kPartKnowledge | kPartJournal | kPartNpcs | kPartTemplates | kPartLines | kPartQueries | kPartEvents | kPartItems;
constexpr uint32_t kQueryUsers = kPartJournal | kPartNpcs | kPartTemplates | kPartLines;

void put32(Bytes& b, size_t at, uint32_t value) { std::memcpy(b.data() + at, &value, 4); }
void array(Bytes& b, size_t field, size_t bytes, uint32_t count) {
    const size_t at = b.size();
    b.resize(at + bytes);
    put32(b, field, static_cast<uint32_t>(at - field));
    put32(b, field + 4, count);
}
// A GameKnowledgeResource with one world object (id 1) and one player object (id 2), in the layout every build has.
Bytes knowledge() {
    Bytes b(72);
    for (const auto& [field, stride, id] : {std::tuple<size_t, size_t, uint32_t>{0, 12, 1}, {24, 24, 2}}) {
        array(b, field, 8, 1); put32(b, b.size() - 4, 1);
        array(b, field + 8, 4, 1); put32(b, b.size() - 4, id);
        array(b, field + 16, stride, 1); put32(b, b.size() - stride, id);
    }
    return b;
}
// An ItemKnowledgeResource with two buckets and the rows of items 4 (bucket 0) and 3 (bucket 1): 3 locks Recipes and
// Inspected and has a name lock, as some of the game's rows do.
Bytes items() {
    Bytes b(24);
    array(b, 0, 16, 2); put32(b, b.size() - 16, 0); put32(b, b.size() - 12, 1); put32(b, b.size() - 8, 1); put32(b, b.size() - 4, 1);
    array(b, 8, 8, 2); put32(b, b.size() - 8, 4); put32(b, b.size() - 4, 3);
    array(b, 16, 112, 2);
    const size_t rows = b.size() - 112;
    put32(b, rows, 4); b[rows + 4] = 0x10;
    put32(b, rows + 56, 3); b[rows + 56 + 4] = 0x18; put32(b, rows + 56 + 8, 0xabcd1234);
    return b;
}
KnowledgeDef flags_def(uint32_t id) {
    KnowledgeDef d;
    d.id = id, d.type = kFlags, d.world = true, d.player = true, d.expected_flags = 3, d.name = "test:flags";
    return d;
}
bool has(const std::string& s, const std::string& part) { return s.find(part) != std::string::npos; }

// A part that does not read is off, with the reason; the rest stay on.
void one_name_off() {
    struct Case { const char* drop; uint32_t off; const char* why; };
    const Case cases[] = {
        {"quests/blob.count", kAll & ~kPartEvents, "sigdb quests/blob.count is not resolved"},  // events have no BlobArray
        {"keen::NpcResource.debugName", kPartNpcs, "keen::NpcResource.debugName is missing"},
        {"keen::KnowledgeType::Flags", kPartKnowledge | kPartLines, "keen::KnowledgeType::Flags is missing"},
        {"keen::CompareOperator::Equals", kQueryUsers, "keen::CompareOperator::Equals is missing"},
        {"keen::KnowledgeQueryData", kQueryUsers, "keen::KnowledgeQueryData is missing"},
        {"keen::NpcDialogFarewellResource:keen::NpcDialogOptionResourceBase", kPartLines,
         "keen::NpcDialogFarewellResource no longer derives from keen::NpcDialogOptionResourceBase"},
        {"keen::GameKnowledgeQueryResourceDb.queries", kPartQueries, "keen::GameKnowledgeQueryResourceDb.queries is missing"},
        {"keen::ecs::ServerSelectDialogOptionEvent.selectedOptionId", kPartEvents,
         "keen::ecs::ServerSelectDialogOptionEvent.selectedOptionId is missing"},
        {"keen::ecs::MapMarker.markerId", kPartTemplates, "keen::ecs::MapMarker.markerId is missing"},
        {"keen::ecs::CraftingInteraction.workshopId", kPartTemplates, "keen::ecs::CraftingInteraction.workshopId is missing"},
        {"keen::JournalEntryResource.voiceover", kPartJournal, "keen::JournalEntryResource.voiceover is missing"},
        {"keen::JournalRegistryResource.collections", kPartJournal, "keen::JournalRegistryResource.collections is missing"},
        {"keen::JournalCollectionResource", kPartJournal, "keen::JournalCollectionResource is missing"},
        {"keen::PlayerKnowledgeMap.keys", kPartKnowledge, "keen::PlayerKnowledgeMap.keys is missing"},
        {"keen::StaticHashMapEntry", kPartKnowledge | kPartItems, "keen::StaticHashMapEntry is missing"},
        {"keen::ItemKnowledge.lockedKnowledgeMask", kPartItems, "keen::ItemKnowledge.lockedKnowledgeMask is missing"},
        {"keen::ItemKnowledgeResource.values", kPartItems, "keen::ItemKnowledgeResource.values is missing"},
        {"keen::ItemKnowledgeFlag::Inspected", kPartItems, "keen::ItemKnowledgeFlag::Inspected is missing"},
    };
    for (const Case& c : cases) {
        Layout l;
        CHECK(!resolve_layout(quest_fixture::source(c.drop), &l));
        CHECK(l.ok == (kAll & ~c.off));
        CHECK(has(l.refusal(c.off), c.why));
        CHECK(has(l.refusal(c.off), "does not read on this build"));
        if (c.off != kAll) CHECK(l.refusal(kAll & ~c.off).empty());
    }
}

// A field of another width than Kiln reads, maps that differ, a non-u32 key: off, not read at the wrong width.
void shapes_off() {
    auto with_field = [](std::string type, std::string field, uint64_t at, uint32_t size) {
        LayoutSource s = quest_fixture::source();
        auto inner = s.field;
        s.field = [=](std::string_view t, std::string_view f, uint64_t* o, uint32_t* z) {
            if (t == type && f == field) { *o = at, *z = size; return true; }
            return inner(t, f, o, z);
        };
        return s;
    };
    Layout l;
    CHECK(!resolve_layout(with_field("keen::NpcResource", "id", 0, 8), &l));
    CHECK(l.ok == (kAll & ~kPartNpcs));
    CHECK(has(l.refusal(kPartNpcs), "keen::NpcResource.id is 8 bytes, not what Kiln reads there"));
    CHECK(!resolve_layout(with_field("keen::PlayerKnowledgeMap", "keys", 16, 8), &l));
    CHECK(l.ok == (kAll & ~kPartKnowledge));
    CHECK(has(l.refusal(kPartKnowledge), "keen::WorldKnowledgeMap and keen::PlayerKnowledgeMap differ"));
    CHECK(!resolve_layout(with_field("keen::JournalEntryResource", "knowledgeRequirement", 16, 16), &l));
    CHECK(l.ok == (kAll & ~kPartJournal));
    LayoutSource wide = quest_fixture::source();
    auto size = wide.size;
    wide.size = [size](std::string_view t) -> uint32_t { return t == "keen::KnowledgeId" ? 8 : size(t); };
    CHECK(!resolve_layout(wide, &l));
    CHECK(l.ok == (kAll & ~kPartKnowledge));
    CHECK(has(l.refusal(kPartKnowledge), "keen::KnowledgeId is not a u32"));
    LayoutSource bad_blob = quest_fixture::source();
    bad_blob.constant = [](std::string_view, int64_t* v) { *v = 0x40; return true; };
    CHECK(!resolve_layout(bad_blob, &l));
    CHECK(l.ok == kPartEvents);  // every part with a BlobArray is off; the dialogue events have none
    LayoutSource none;  // no kiln.types at all
    CHECK(!resolve_layout(none, &l));
    CHECK(l.ok == 0);
    CHECK(has(l.refusal(kPartJournal), "the game's type registry is not available"));
}

// Every value of the fixture lands where the builders read it (the build's own numbers, proven on 7 builds).
void fixture_values() {
    Layout l;
    CHECK(resolve_layout(quest_fixture::source(), &l));
    CHECK(l.ok == kAll);
    CHECK(l.blob_count == 4 && l.query_size == 12 && l.know_size == 72 && l.npc_size == 136 && l.npc_debug_name == 0x80);
    CHECK(l.know_player == 0x18 && l.world_obj == 12 && l.player_obj == 24 && l.obj_type == 7 && l.obj_skill_points == 0x14);
    CHECK(l.quest_size == 44 && l.step_size == 72 && l.reward_size == 24 && l.quest_rewards == 0x24 && l.step_level == 0x44);
    CHECK(l.dialog_size == 120 && l.dialog_resource == 0x14 && l.dlg_options == 0x4c && l.init_size == 68 && l.option_text == 0x40);
    CHECK(l.craft_workshop == 0 && l.craft_workshop_id == 16 && l.craft_interact_workshop == 12 && l.craft_interact_workshop_id == 28);
    CHECK(l.qres_size == 48 && l.qdb_queries == 0x10 && l.qres_knowledge == 0x20 && l.ev_size == 24 && l.ev_type == 0x14);
    CHECK(l.kt_flags == 2 && l.qt_flag == 3 && l.cmp_equals == 2 && l.cmp_greater == 0);
    CHECK(l.items_size == 24 && l.items_entries == 0 && l.items_keys == 8 && l.items_values == 16 && l.item_key_size == 4);
    CHECK(l.item_row == 56 && l.item_id == 0 && l.item_locked == 4 && l.item_inspected == 4);
}

// The item knowledge rows (since 0.2.0-dev.32.36, kiln#254): a tracked item gets the game's common row, Inspected locked
// and nothing else; the game's rows and their bytes stay; an id with a row, 0 and repeats add nothing; a build that
// renumbered keen::ItemKnowledgeFlag gets its own bit; a part that does not read refuses.
void item_rows() {
    quest_fixture::use();
    const Bytes res = items();
    uint32_t rows = 0;
    CHECK(item_knowledge_count(res.data(), res.size(), &rows) && rows == 2);
    CHECK(item_knowledge_find(res.data(), res.size(), 3) && item_knowledge_find(res.data(), res.size(), 4));
    CHECK(!item_knowledge_find(res.data(), res.size(), 5));
    Bytes out;
    size_t added = 9;
    std::string err;
    CHECK(rebuild_item_knowledge(res.data(), res.size(), {0, 3, 4, 3}, &out, &added, &err));
    CHECK(added == 0 && out.empty());  // nothing new: nothing built
    CHECK(rebuild_item_knowledge(res.data(), res.size(), {0x00be1700, 7, 0x00be1700, 3, 0}, &out, &added, &err));
    CHECK(added == 2);
    CHECK(item_knowledge_count(out.data(), out.size(), &rows) && rows == 4);
    CHECK(std::equal(res.begin() + 24, res.end(), out.begin() + 24));  // the game's arrays stay where they were
    for (const uint32_t id : {0x00be1700u, 7u}) {
        const uint8_t* row = item_knowledge_find(out.data(), out.size(), id);
        CHECK(row != nullptr);
        if (!row) continue;
        uint32_t key = 0;
        std::memcpy(&key, row, 4);
        CHECK(key == id && row[4] == 0x10);
        CHECK(std::all_of(row + 5, row + 56, [](uint8_t c) { return c == 0; }));  // no lock, no texts
    }
    const uint8_t* game = item_knowledge_find(out.data(), out.size(), 3);
    uint32_t lock = 0;
    if (game) std::memcpy(&lock, game + 8, 4);
    CHECK(game && game[4] == 0x18 && lock == 0xabcd1234);  // the game's row as it was
    CHECK(item_knowledge_find(out.data(), out.size(), 4) != nullptr);
    // a renumbered flag: the build's bit
    LayoutSource renumbered = quest_fixture::source();
    auto value = renumbered.value;
    renumbered.value = [value](std::string_view t, std::string_view n) -> int64_t {
        return t == "keen::ItemKnowledgeFlag" && n == "Inspected" ? 6 : value(t, n);
    };
    Layout l;
    CHECK(resolve_layout(renumbered, &l));
    set_layout(l);
    CHECK(rebuild_item_knowledge(res.data(), res.size(), {9}, &out, &added, &err) && added == 1);
    const uint8_t* row = item_knowledge_find(out.data(), out.size(), 9);
    CHECK(row && row[4] == 0x40);
    // off: refused with the reason, nothing read
    resolve_layout(quest_fixture::source("keen::ItemKnowledge.lockedKnowledgeMask"), &l);
    set_layout(l);
    CHECK(!rebuild_item_knowledge(res.data(), res.size(), {9}, &out, &added, &err) && out.empty() && added == 0);
    CHECK(err == l.refusal(kPartItems) && has(err, "item knowledge layout does not read"));
    CHECK(!item_knowledge_count(res.data(), res.size(), &rows));
    CHECK(item_knowledge_find(res.data(), res.size(), 3) == nullptr);
    // a damaged resource does not read
    quest_fixture::use();
    Bytes broken = res;
    put32(broken, 4, 3);  // three buckets: not a power of two
    CHECK(!rebuild_item_knowledge(broken.data(), broken.size(), {9}, &out, &added, &err) && has(err, "does not read"));
}

// Before the layout is read, and with a part off: the builders and readers refuse with the reason.
void refusals() {
    const Bytes res = knowledge();
    Bytes out;
    std::string err;
    uint32_t w = 0, p = 0;
    CHECK(!layout_set());
    CHECK(!rebuild_knowledge(res.data(), res.size(), {flags_def(7)}, &out, &err));
    CHECK(has(err, "the game's knowledge layout does not read on this build (not read yet)"));
    CHECK(!knowledge_counts(res.data(), res.size(), &w, &p));
    CHECK(knowledge_find(res.data(), res.size(), false, 1) == nullptr);
    CHECK(!rebuild_journal(res.data(), res.size(), {}, &out, &err));
    CHECK(has(err, "journal layout does not read"));

    Layout off;
    resolve_layout(quest_fixture::source("keen::NpcResource.debugName"), &off);
    set_layout(off);
    CHECK(layout_set());
    err.clear();
    CHECK(!rebuild_npcs(res.data(), res.size(), {}, &out, &err, kMaxNpcs));
    CHECK(err == off.refusal(kPartNpcs));
    CHECK(npc_count(res.data(), res.size()) == 0);
    CHECK(npc_ids(res.data(), res.size()).empty());
    CHECK(knowledge_counts(res.data(), res.size(), &w, &p) && w == 1 && p == 1);  // knowledge still reads
}

// The build's numbers for Kiln's kinds, by name: a build that renumbered keen::KnowledgeType gets its own numbers.
void enum_numbers_by_name() {
    const Bytes res = knowledge();
    LayoutSource renumbered = quest_fixture::source();
    auto value = renumbered.value;
    renumbered.value = [value](std::string_view t, std::string_view n) -> int64_t {
        const int64_t v = value(t, n);
        return t == "keen::KnowledgeType" ? v + 4 : v;
    };
    for (const auto& [src, want] : {std::pair<LayoutSource, uint8_t>{renumbered, 6}, {quest_fixture::source(), 2}}) {
        Layout l;
        CHECK(resolve_layout(src, &l));
        set_layout(l);
        Bytes out;
        std::string err;
        CHECK(rebuild_knowledge(res.data(), res.size(), {flags_def(7)}, &out, &err));
        const uint8_t* world = knowledge_find(out.data(), out.size(), false, 7);
        const uint8_t* player = knowledge_find(out.data(), out.size(), true, 7);
        CHECK(world && world[l.obj_type] == want);
        CHECK(player && player[l.obj_type] == want);
        CHECK(knowledge_find(out.data(), out.size(), false, 1) != nullptr);
    }
}
// A query in the game's data back in Kiln's kinds, by name; a number with no name is refused, not guessed.
void queries_by_name() {
    LayoutSource renumbered = quest_fixture::source();
    auto value = renumbered.value;
    renumbered.value = [value](std::string_view t, std::string_view n) -> int64_t {
        const int64_t v = value(t, n);
        return t == "keen::CompareOperator" ? 2 - v : t == "keen::KnowledgeQueryDataType" ? v + 8 : v;
    };
    Layout l;
    CHECK(resolve_layout(renumbered, &l));
    uint8_t raw[16] = {};
    std::memcpy(raw + l.q_id, "\x34\x12\x00\x00", 4);
    raw[l.q_value] = 5;
    raw[l.q_cmp] = l.cmp_equals;  // 0 on this "build"
    raw[l.q_type] = l.qt_count;   // 10
    raw[l.q_explicit] = 1;
    Query q;
    CHECK(decode_query(l, raw, &q) && q.id == 0x1234 && q.value == 5 && q.cmp == kCmpEquals && q.type == kQueryCount &&
          q.explicit_player == 1);
    raw[l.q_type] = 2;  // the fixture's SimpleCount: no name on this build
    CHECK(!decode_query(l, raw, &q));
    // kiln.knowledge's query(): Kiln's kinds into the game's numbers by name; a kind that is none of Kiln's is refused
    uint8_t enc[16] = {0xee, 0xee, 0xee, 0xee, 0xee, 0xee, 0xee, 0xee, 0xee, 0xee, 0xee, 0xee, 0xee, 0xee, 0xee, 0xee};
    CHECK(encode_query(l, Query{0x1234, 5, kCmpGreater, kQueryFlag, 1}, enc, sizeof enc));  // GreaterThan 2, SimpleFlag 11
    CHECK(enc[l.q_cmp] == 2 && enc[l.q_type] == 11 && enc[l.q_explicit] == 1 && enc[l.q_value] == 5 &&
          enc[l.query_size - 1] == 0);
    CHECK(decode_query(l, enc, &q) && q.id == 0x1234 && q.cmp == kCmpGreater && q.type == kQueryFlag);
    CHECK(!encode_query(l, Query{0x1234, 5, kCmpEquals + 1, kQueryBool, 0}, enc, sizeof enc));
    CHECK(!encode_query(l, Query{0x1234, 5, kCmpEquals, kQueryFlag + 1, 0}, enc, sizeof enc));
    CHECK(!encode_query(l, Query{0x1234, 5, kCmpEquals, kQueryBool, 0}, enc, l.query_size - 1));  // no room
    Layout off;
    resolve_layout(quest_fixture::source("keen::KnowledgeQueryData.compareOperator"), &off);
    CHECK(!off.query_ok() && !decode_query(off, raw, &q));
    CHECK(!encode_query(off, Query{0x1234, 5, kCmpEquals, kQueryBool, 0}, enc, sizeof enc));
}

// The query db and the GameKnowledgeResource by type: the game's own, never a mod's new resource of that type.
void game_resource_of_type() {
    size_t games = 9;
    const auto none_new = [](size_t) { return false; };
    CHECK(game_resource(1, none_new, &games) == 0 && games == 1);
    CHECK(game_resource(0, none_new, &games) == -1 && games == 0);
    CHECK(game_resource(2, none_new, &games) == -1 && games == 2);  // two of the game's: which? none
    // a mod added one (listed first or last): the game's is still found
    CHECK(game_resource(2, [](size_t i) { return i == 0; }, &games) == 1 && games == 1);
    CHECK(game_resource(3, [](size_t i) { return i != 1; }, &games) == 1 && games == 1);
    CHECK(game_resource(1, [](size_t) { return true; }, &games) == -1 && games == 0);  // only a mod's: not the game's
}

// "npc:<debugName>.unlock": the entry's unlockRequirement id, read with the layout; off, no name resolves.
void npc_unlock_names() {
    Layout l;
    CHECK(resolve_layout(quest_fixture::source(), &l));
    set_layout(l);
    Bytes b(8 + l.npc_size);
    put32(b, l.npcs_array, 8 - l.npcs_array);
    put32(b, l.npcs_array + l.blob_count, 1);
    const size_t e = 8;
    put32(b, e + l.npc_id, 77);
    put32(b, e + l.npc_unlock + l.q_id, 0xabc);
    const size_t name = b.size();
    b.insert(b.end(), {'F', 'i', 's', 'h', 'e', 'r'});
    put32(b, e + l.npc_debug_name, static_cast<uint32_t>(name - (e + l.npc_debug_name)));
    put32(b, e + l.npc_debug_name + l.blob_count, 6);
    uint32_t id = 0;
    CHECK(npc_unlock_by_name(b.data(), b.size(), "Fisher", &id) && id == 0xabc);
    CHECK(!npc_unlock_by_name(b.data(), b.size(), "Nobody", &id));
    CHECK(!npc_unlock_by_name(b.data(), b.size() - 1, "Fisher", &id));  // the name runs past the resource
    Layout off;
    resolve_layout(quest_fixture::source("keen::NpcResource.unlockRequirement"), &off);
    set_layout(off);
    CHECK(!npc_unlock_by_name(b.data(), b.size(), "Fisher", &id));
    set_layout(l);
}

// JournalRegistryResource.collections and client-only FbUiBundle.loreCategories.
void journal_collections_and_ui_bundle() {
    Layout l;
    CHECK(resolve_layout(quest_fixture::source(), &l));
    set_layout(l);
    // Synthetic JournalRegistryResource with 1 existing vanilla collection (1 page) and 0 quests.
    Bytes jr(l.journal_size);
    array(jr, l.journal_collections, l.collection_size, 1);
    const size_t vc = jr.size() - l.collection_size;
    put32(jr, vc + l.quest_entry_id, 0x11112222u);
    put32(jr, vc + l.quest_lore, 0x33334444u);
    put32(jr, vc + l.quest_name, 0x55556666u);
    put32(jr, vc + l.quest_document, 0x55556666u);
    put32(jr, vc + l.quest_priority, 40u);
    jr[vc + l.quest_tutorial] = 0;
    array(jr, vc + l.quest_entries, l.step_size, 1);
    put32(jr, jr.size() - l.step_size + l.step_entry_id, 0x77778888u);

    JournalCollectionDef tut;
    tut.entry_id = 0xaaaa0001u;
    tut.name = 0xaaaa0002u;
    tut.document = 0xaaaa0002u;
    tut.priority = 120u;
    tut.is_tutorial = 1;
    JournalStepDef p1, p2;
    p1.entry_id = 0xbbbb0001u;
    p1.name = 0xbbbb0002u;
    p1.text = 0xbbbb0003u;
    p1.item_icon = 0x12345678u;
    p2.entry_id = 0xbbbb0011u;
    p2.name = 0xbbbb0012u;
    p2.text = 0xbbbb0013u;
    p2.visible = query_bool(0xcccc0001u);
    p2.visible.explicit_player = 1;
    tut.entries = {p1, p2};

    Bytes built;
    std::string err;
    CHECK(rebuild_journal(jr.data(), jr.size(), {}, {tut}, &built, &err));
    CHECK(err.empty());
    auto rd32 = [](const uint8_t* p) { uint32_t v; std::memcpy(&v, p, 4); return v; };
    const int32_t rel = static_cast<int32_t>(rd32(built.data() + l.journal_collections));
    const uint32_t cnt = rd32(built.data() + l.journal_collections + l.blob_count);
    CHECK(cnt == 2);
    const size_t base = static_cast<size_t>(static_cast<int64_t>(l.journal_collections) + rel);
    // Existing vanilla collection and its inner entries pointer stayed intact.
    CHECK(rd32(built.data() + base + l.quest_entry_id) == 0x11112222u);
    const int32_t vrel = static_cast<int32_t>(rd32(built.data() + base + l.quest_entries));
    const size_t ventry = static_cast<size_t>(static_cast<int64_t>(base + l.quest_entries) + vrel);
    CHECK(rd32(built.data() + ventry + l.step_entry_id) == 0x77778888u);
    // Added tutorial collection + 2 pages.
    const size_t c1 = base + l.collection_size;
    CHECK(rd32(built.data() + c1 + l.quest_entry_id) == 0xaaaa0001u);
    CHECK(rd32(built.data() + c1 + l.quest_priority) == 120u);
    CHECK(built[c1 + l.quest_tutorial] == 1);
    const uint32_t pcnt = rd32(built.data() + c1 + l.quest_entries + l.blob_count);
    const size_t pbase = static_cast<size_t>(static_cast<int64_t>(c1 + l.quest_entries) +
                                             static_cast<int32_t>(rd32(built.data() + c1 + l.quest_entries)));
    CHECK(pcnt == 2);
    CHECK(rd32(built.data() + pbase + l.step_entry_id) == 0xbbbb0001u);
    CHECK(rd32(built.data() + pbase + l.step_icon) == 0x12345678u);
    CHECK(rd32(built.data() + pbase + l.step_visible + l.q_id) == 0u);  // from the start
    const size_t ep2 = pbase + l.step_size;
    CHECK(rd32(built.data() + ep2 + l.step_entry_id) == 0xbbbb0011u);
    CHECK(rd32(built.data() + ep2 + l.step_visible + l.q_id) == 0xcccc0001u);
    CHECK(built[ep2 + l.step_visible + l.q_explicit] == 1);

    // Zero entry_id collection is refused.
    tut.entry_id = 0;
    CHECK(!rebuild_journal(jr.data(), jr.size(), {}, {tut}, &built, &err));

    // Client-only FbUiBundle layout resolution and refusal when missing (dedicated server shape).
    UiBundleLayout uoff;
    CHECK(!resolve_ui_bundle_layout(quest_fixture::ui_bundle_source("keen::FbUiBundle.loreCategories"), &uoff));
    CHECK(!uoff.ok && has(uoff.why, "loreCategories"));
    set_ui_bundle_layout(uoff);
    Bytes ub(83600);
    size_t added = 99;
    UiLoreCategoryDef cat;
    CHECK(parse_guid("11111111-2222-4333-8444-555555555555", &cat.name_guid));
    CHECK(!rebuild_ui_bundle(ub.data(), ub.size(), {cat}, &built, &added, &err) && added == 0);

    // Full FbUiBundle round-trip: dedup existing category, clone vanilla tile art, write custom texture art.
    UiBundleLayout uok;
    CHECK(resolve_ui_bundle_layout(quest_fixture::ui_bundle_source(), &uok) && uok.ok);
    set_ui_bundle_layout(uok);
    Guid vanilla_cat, custom_cat1, custom_cat2, custom_tex;
    CHECK(parse_guid("aaaaaaaa-1111-4222-8333-000000000001", &vanilla_cat));
    CHECK(parse_guid("bbbbbbbb-1111-4222-8333-000000000002", &custom_cat1));
    CHECK(parse_guid("cccccccc-1111-4222-8333-000000000003", &custom_cat2));
    CHECK(parse_guid("dddddddd-1111-4222-8333-000000000004", &custom_tex));
    array(ub, uok.lore_categories, uok.category_size, 1);
    const size_t vc0 = ub.size() - uok.category_size;
    std::memcpy(ub.data() + vc0 + uok.category_name, vanilla_cat.b, 16);
    for (size_t i = 0; i < uok.art_size; ++i) ub[vc0 + uok.category_art + i] = static_cast<uint8_t>(0x30 + i);
    UiLoreCategoryDef dup{vanilla_cat};
    UiLoreCategoryDef cloned{custom_cat1};
    UiLoreCategoryDef themed{custom_cat2, true, custom_tex, std::array<float, 2>{0.25f, 0.75f}, 1.25f, 0};
    CHECK(rebuild_ui_bundle(ub.data(), ub.size(), {dup, cloned, themed, cloned}, &built, &added, &err));
    CHECK(added == 2 && !built.empty());
    const uint32_t ucnt = rd32(built.data() + uok.lore_categories + uok.blob_count);
    const size_t ubase = static_cast<size_t>(static_cast<int64_t>(uok.lore_categories) +
                                             static_cast<int32_t>(rd32(built.data() + uok.lore_categories)));
    CHECK(ucnt == 3);
    CHECK(std::memcmp(built.data() + ubase + uok.category_size + uok.category_name, custom_cat1.b, 16) == 0);
    // Cloned art matches vanilla tile byte-for-byte.
    CHECK(std::memcmp(built.data() + ubase + uok.category_size + uok.category_art,
                      ub.data() + vc0 + uok.category_art, uok.art_size) == 0);
    // Custom art has custom texture GUID.
    const size_t t2 = ubase + 2 * uok.category_size;
    CHECK(std::memcmp(built.data() + t2 + uok.category_name, custom_cat2.b, 16) == 0);
    CHECK(std::memcmp(built.data() + t2 + uok.category_art + uok.art_texture, custom_tex.b, 16) == 0);
    auto rdf = [](const uint8_t* p) { float v; std::memcpy(&v, p, 4); return v; };
    CHECK(rdf(built.data() + t2 + uok.category_art + uok.art_pivot) == 0.25f && rdf(built.data() + t2 + uok.category_art + uok.art_pivot + 4) == 0.75f);
    CHECK(rdf(built.data() + t2 + uok.category_art + uok.art_scale) == 1.25f);
    // A pivot or scale the mod gives stands over a copied tile's (0, 0 is a value too), and one it does not give is the
    // copied tile's; with a texture of its own and no values, the middle and 1.
    {
        UiLoreCategoryDef moved{custom_cat1}, sized{custom_cat2}, plain;
        moved.pivot = std::array<float, 2>{0.0f, 0.0f};
        sized.scale_tweak = 2.0f;
        CHECK(parse_guid("eeeeeeee-1111-4222-8333-000000000005", &plain.name_guid));
        plain.has_art = true;
        plain.art_texture = custom_tex;
        Bytes b2;
        size_t n2 = 0;
        CHECK(rebuild_ui_bundle(ub.data(), ub.size(), {moved, sized, plain}, &b2, &n2, &err) && n2 == 3);
        const size_t base2 = static_cast<size_t>(static_cast<int64_t>(uok.lore_categories) + static_cast<int32_t>(rd32(b2.data() + uok.lore_categories)));
        const auto art = [&](size_t i) { return b2.data() + base2 + i * uok.category_size + uok.category_art; };
        const uint8_t* game = ub.data() + vc0 + uok.category_art;
        CHECK(rdf(art(1) + uok.art_pivot) == 0.0f && rdf(art(1) + uok.art_pivot + 4) == 0.0f);
        CHECK(std::memcmp(art(1) + uok.art_scale, game + uok.art_scale, 4) == 0 && std::memcmp(art(1) + uok.art_texture, game + uok.art_texture, 16) == 0);
        CHECK(rdf(art(2) + uok.art_scale) == 2.0f && std::memcmp(art(2) + uok.art_pivot, game + uok.art_pivot, 8) == 0);
        CHECK(rdf(art(3) + uok.art_pivot) == 0.5f && rdf(art(3) + uok.art_pivot + 4) == 0.5f && rdf(art(3) + uok.art_scale) == 1.0f);
    }
    // Re-applying same categories adds 0 and leaves out empty.
    CHECK(rebuild_ui_bundle(built.data(), built.size(), {dup, cloned, themed}, &ub, &added, &err) && added == 0 && ub.empty());
}
}  // namespace

int main() {
    refusals();  // first: nothing has set the layout yet
    one_name_off();
    shapes_off();
    fixture_values();
    enum_numbers_by_name();
    queries_by_name();
    game_resource_of_type();
    npc_unlock_names();
    item_rows();
    journal_collections_and_ui_bundle();
    std::printf("quest_layout_test: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
