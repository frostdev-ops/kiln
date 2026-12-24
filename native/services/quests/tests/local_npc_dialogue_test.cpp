// SPDX-License-Identifier: MIT
// Host unit tests for kiln.knowledge's read-only client NPC dialogue snapshot (local_npc_dialogue_core.h, kiln#435).
// Runs under ASan/UBSan and TSan without a game executable.
#include <atomic>
#include <cassert>
#include <cstdio>
#include <cstring>
#include <memory>
#include <thread>
#include <vector>

#include "local_npc_dialogue_core.h"
#include "quest_layout_fixture.h"

namespace nd = kiln::knowledge::npc_dialogue;
namespace qb = kiln::qb;

namespace {

void wr32(std::vector<uint8_t>& b, size_t at, uint32_t v) { std::memcpy(b.data() + at, &v, 4); }
size_t alloc(std::vector<uint8_t>& b, size_t n, size_t align = 4) {
    size_t at = (b.size() + align - 1) / align * align;
    b.resize(at + n, 0);
    return at;
}
void set_blob(const qb::Layout& L, std::vector<uint8_t>& b, size_t field, size_t target, uint32_t count) {
    wr32(b, field, count ? static_cast<uint32_t>(static_cast<int64_t>(target) - static_cast<int64_t>(field)) : 0u);
    wr32(b, field + L.blob_count, count);
}
qb::Query query_extern(uint32_t id) { return qb::Query{id, 0, qb::kCmpEquals, qb::kQueryExtern, 0}; }

void put_query(const qb::Layout& L, std::vector<uint8_t>& b, size_t at, qb::Query q) {
    assert(qb::encode_query(L, q, b.data() + at, L.query_size));
}

nd::QueryActionLayout fixture_action_layout(const qb::Layout& L) {
    nd::QueryActionLayout a{};
    a.actions_off = 24;
    a.action_size = 24;
    a.action_type = 0;
    a.action_query = 12;
    a.kind_knowledge = 0;
    a.kind_query = 1;
    a.has_kind_knowledge = true;
    a.has_kind_query = true;
    assert(a.valid(L));
    return a;
}

// Synthetic blobs matching keen::GameKnowledgeQueryResourceDb, JournalRegistryResource, and TemplateResource(NpcDialog).
constexpr uint32_t kQuestBarber = 0x1001u;
constexpr uint32_t kQuestMain = 0x1002u;
constexpr uint32_t kQuestProgress = 0x1003u;
constexpr uint32_t kQuestNested = 0x1004u;

constexpr uint32_t kKnowBarberUnlock = 0x2001u;
constexpr uint32_t kKnowMainDone = 0x2002u;
constexpr uint32_t kKnowNestedLeaf = 0x2003u;

constexpr uint32_t kNamedQueryA = 0x3001u;
constexpr uint32_t kNamedQueryB = 0x3002u;

constexpr uint32_t kOptBarber = 0x4001u;     // Barber-style Hint option unlocking kKnowBarberUnlock
constexpr uint32_t kOptMainReq = 0x4002u;    // Option whose requirement references kKnowMainDone + unlocks kKnowBarberUnlock
constexpr uint32_t kOptProgress = 0x4003u;   // Option whose own optionId is in progressStepsRequirement
constexpr uint32_t kOptNested = 0x4004u;     // Option requiring kNamedQueryA (cyclic A <-> B -> kKnowNestedLeaf)
constexpr uint32_t kOptFlavor = 0x4005u;     // Static hint None, not tied to any quest

std::vector<uint8_t> build_query_db(const qb::Layout& L, const nd::QueryActionLayout& A) {
    std::vector<uint8_t> b;
    alloc(b, 32);
    const size_t qarr = alloc(b, 2 * L.qres_size);
    set_blob(L, b, L.qdb_queries, qarr, 2);

    // Query A: actions = [ Query(B) ]
    const size_t qa = qarr;
    wr32(b, qa + L.qres_id, kNamedQueryA);
    const size_t qa_acts = alloc(b, 1 * A.action_size);
    set_blob(L, b, qa + A.actions_off, qa_acts, 1);
    b[qa_acts + A.action_type] = A.kind_query;
    put_query(L, b, qa_acts + A.action_query, query_extern(kNamedQueryB));

    // Query B: actions = [ Query(A) (cycle!), Knowledge(kKnowNestedLeaf) ]
    const size_t qb_off = qarr + L.qres_size;
    wr32(b, qb_off + L.qres_id, kNamedQueryB);
    const size_t qb_acts = alloc(b, 2 * A.action_size);
    set_blob(L, b, qb_off + A.actions_off, qb_acts, 2);
    b[qb_acts + A.action_type] = A.kind_query;
    put_query(L, b, qb_acts + A.action_query, query_extern(kNamedQueryA));
    b[qb_acts + A.action_size + A.action_type] = A.kind_knowledge;
    put_query(L, b, qb_acts + A.action_size + A.action_query, qb::query_bool(kKnowNestedLeaf));
    return b;
}

std::vector<uint8_t> build_journal(const qb::Layout& L) {
    std::vector<uint8_t> b;
    alloc(b, L.journal_size);
    const size_t qarr = alloc(b, 4 * L.quest_size);
    set_blob(L, b, L.journal_quests, qarr, 4);

    // Quest 0: kQuestBarber — step.visible = SimpleBool(kKnowBarberUnlock)
    {
        const size_t q = qarr + 0 * L.quest_size;
        wr32(b, q + L.quest_entry_id, kQuestBarber);
        const size_t s = alloc(b, L.step_size);
        set_blob(L, b, q + L.quest_entries, s, 1);
        put_query(L, b, s + L.step_visible, qb::query_bool(kKnowBarberUnlock));
    }
    // Quest 1: kQuestMain — step.done = SimpleBool(kKnowMainDone)
    {
        const size_t q = qarr + 1 * L.quest_size;
        wr32(b, q + L.quest_entry_id, kQuestMain);
        const size_t s = alloc(b, L.step_size);
        set_blob(L, b, q + L.quest_entries, s, 1);
        put_query(L, b, s + L.step_done, qb::query_bool(kKnowMainDone));
    }
    // Quest 2: kQuestProgress — step.progressStepsRequirement[0] = SimpleBool(kOptProgress)
    {
        const size_t q = qarr + 2 * L.quest_size;
        wr32(b, q + L.quest_entry_id, kQuestProgress);
        const size_t s = alloc(b, L.step_size);
        set_blob(L, b, q + L.quest_entries, s, 1);
        const size_t p = alloc(b, L.query_size);
        set_blob(L, b, s + L.step_progress, p, 1);
        put_query(L, b, p, qb::query_bool(kOptProgress));
    }
    // Quest 3: kQuestNested — step.visible = SimpleBool(kKnowNestedLeaf)
    {
        const size_t q = qarr + 3 * L.quest_size;
        wr32(b, q + L.quest_entry_id, kQuestNested);
        const size_t s = alloc(b, L.step_size);
        set_blob(L, b, q + L.quest_entries, s, 1);
        put_query(L, b, s + L.step_visible, qb::query_bool(kKnowNestedLeaf));
    }
    return b;
}

std::vector<uint8_t> build_npc_template(const qb::Layout& L) {
    std::vector<uint8_t> b;
    alloc(b, L.tpl_size);
    // TemplateResource.components: BlobArray<BlobVariant { u32 type, i32 rel (from +4), u32 size }> (12 bytes each).
    const size_t comp_arr = alloc(b, 12);
    set_blob(L, b, L.tpl_components, comp_arr, 1);
    const size_t dlg_comp = alloc(b, L.dialog_size);
    wr32(b, comp_arr + 0, qb::kCompNpcDialog);
    wr32(b, comp_arr + 4, static_cast<uint32_t>(static_cast<int64_t>(dlg_comp) - static_cast<int64_t>(comp_arr + 4)));
    wr32(b, comp_arr + 8, L.dialog_size);

    const size_t dlg = dlg_comp + L.dialog_resource;
    const size_t opts = alloc(b, 5 * L.option_size);
    set_blob(L, b, dlg + L.dlg_options, opts, 5);

    // 0: kOptBarber (Hint = 1, unlock kKnowBarberUnlock)
    {
        const size_t o = opts + 0 * L.option_size;
        wr32(b, o + L.line_id, kOptBarber);
        b[o + L.line_hint] = 1;
        const size_t ops = alloc(b, L.op_size);
        set_blob(L, b, o + L.line_ops, ops, 1);
        wr32(b, ops + L.op_id, kKnowBarberUnlock);
    }
    // 1: kOptMainReq (MainQuest = 3, req kKnowMainDone, unlock kKnowBarberUnlock -> 2 quests!)
    {
        const size_t o = opts + 1 * L.option_size;
        wr32(b, o + L.line_id, kOptMainReq);
        b[o + L.line_hint] = 3;
        put_query(L, b, o + L.line_requirement, qb::query_bool(kKnowMainDone));
        const size_t ops = alloc(b, L.op_size);
        set_blob(L, b, o + L.line_ops, ops, 1);
        wr32(b, ops + L.op_id, kKnowBarberUnlock);
    }
    // 2: kOptProgress (Hint = 0, own optionId referenced by kQuestProgress)
    {
        const size_t o = opts + 2 * L.option_size;
        wr32(b, o + L.line_id, kOptProgress);
        b[o + L.line_hint] = 0;
    }
    // 3: kOptNested (Attention = 2, req Extern(kNamedQueryA) -> cycles A<->B -> kKnowNestedLeaf -> kQuestNested)
    {
        const size_t o = opts + 3 * L.option_size;
        wr32(b, o + L.line_id, kOptNested);
        b[o + L.line_hint] = 2;
        put_query(L, b, o + L.line_requirement, query_extern(kNamedQueryA));
    }
    // 4: kOptFlavor (Hint = 0, no quest refs)
    {
        const size_t o = opts + 4 * L.option_size;
        wr32(b, o + L.line_id, kOptFlavor);
        b[o + L.line_hint] = 0;
    }
    return b;
}

std::shared_ptr<const nd::DialogueDataIndex> make_fixture_index() {
    const qb::Layout& L = qb::layout();
    const auto A = fixture_action_layout(L);
    auto qdb = build_query_db(L, A);
    auto jrn = build_journal(L);
    auto tpl = build_npc_template(L);

    auto idx = std::make_shared<nd::DialogueDataIndex>();
    idx->add_query_db(L, A, qdb.data(), qdb.size());
    assert(idx->add_journal(L, jrn.data(), jrn.size()));
    idx->add_template(L, tpl.data(), tpl.size());
    idx->finish();
    return idx;
}

void test_data_index() {
    auto idx = make_fixture_index();
    assert(idx->built());
    assert(idx->option_count() == 5);

    const auto* barber = idx->find(kOptBarber);
    assert(barber && barber->static_hint == 1 && barber->quest_ids == std::vector<uint32_t>{kQuestBarber});

    const auto* multi = idx->find(kOptMainReq);
    assert(multi && multi->static_hint == 3 &&
           multi->quest_ids == (std::vector<uint32_t>{kQuestBarber, kQuestMain}));

    const auto* prog = idx->find(kOptProgress);
    assert(prog && prog->static_hint == 0 && prog->quest_ids == std::vector<uint32_t>{kQuestProgress});

    const auto* nested = idx->find(kOptNested);
    assert(nested && nested->static_hint == 2 && nested->quest_ids == std::vector<uint32_t>{kQuestNested});

    const auto* flavor = idx->find(kOptFlavor);
    assert(flavor && flavor->static_hint == 0 && flavor->quest_ids.empty());
}

struct FakeWorld {
    std::shared_ptr<const nd::DialogueDataIndex> index;
    std::vector<nd::RawNpcRecord> records;
    std::unordered_map<uint32_t, uint8_t> heard_answers;
    int read_map_calls = 0;
    int eval_heard_calls = 0;
    bool fault_map = false;
    bool retry_map = false;
    bool fault_eval = false;
    nd::Store* stop_during_read = nullptr;
    uint32_t stop_session = 0;
};

nd::ReadMapStatus fake_read_map(uintptr_t, std::vector<nd::RawNpcRecord>& out, void* user) {
    auto* w = static_cast<FakeWorld*>(user);
    ++w->read_map_calls;
    if (w->stop_during_read) {
        w->stop_during_read->world_stopped(w->stop_session);
        w->stop_during_read = nullptr;
    }
    if (w->retry_map) return nd::ReadMapStatus::Retry;
    if (w->fault_map) return nd::ReadMapStatus::Fault;
    out = w->records;
    return nd::ReadMapStatus::Ok;
}

uint8_t fake_eval_heard(uintptr_t, uint32_t option_id, void* user) {
    auto* w = static_cast<FakeWorld*>(user);
    ++w->eval_heard_calls;
    if (w->fault_eval) return nd::kEvalFault;
    const auto it = w->heard_answers.find(option_id);
    return it == w->heard_answers.end() ? static_cast<uint8_t>(KILN_NPC_DLG_HEARD_NO) : it->second;
}

std::shared_ptr<const nd::DialogueDataIndex> fake_ensure_index(void* user) {
    return static_cast<FakeWorld*>(user)->index;
}

void test_store_lifecycle_and_reads() {
    nd::Store store;
    FakeWorld w;
    w.index = make_fixture_index();
    w.heard_answers[kOptProgress] = KILN_NPC_DLG_HEARD_NO;
    w.heard_answers[kOptFlavor] = KILN_NPC_DLG_HEARD_YES;

    // Lazy activation: post() does nothing before a caller asks.
    nd::Frame f{};
    f.world = 0x1000;
    f.ui_play = 0x2000;
    f.knowledge = 0x3000;
    f.session = 1;
    f.local_player = 7;
    f.version_ok = true;
    f.version = 10;
    assert(!store.active());
    store.post([](void*) { return nd::Frame{}; }, &fake_read_map, &fake_eval_heard, &fake_ensure_index, &w);
    assert(w.read_map_calls == 0);

    // First summary activates and reports NO_WORLD before any client step ran.
    KilnNpcDialogueSummary sum{};
    sum.size = sizeof sum;
    uint32_t npc_count = 99;
    assert(store.summary(&sum, nullptr, 0, &npc_count) == KILN_OK);
    assert(store.active());
    assert(sum.status == KILN_NPC_DLG_NO_WORLD);
    assert(npc_count == 0);

    // Populate two NPCs: 101 (ready, Barber + Multi + Progress + Flavor) and 102 (incomplete status 1).
    nd::RawNpcRecord npc101{};
    npc101.entity_id = 101;
    npc101.status = nd::kRecordReadyStatus;
    npc101.is_flame = 0;
    npc101.max_hint = 3;
    npc101.options = {
        {kOptBarber, 1},   // static_hint=1, live=1 -> unheard (0 eval calls!)
        {kOptMainReq, 0},  // static_hint=3, live=0 -> heard (0 eval calls!)
        {kOptProgress, 0}, // static_hint=0 -> eval_heard -> NO
        {kOptFlavor, 0},   // static_hint=0 -> eval_heard -> YES
    };
    nd::RawNpcRecord npc102{};
    npc102.entity_id = 102;
    npc102.status = 1;  // incomplete
    npc102.is_flame = 1;
    w.records = {npc101, npc102};

    store.world_started(1);
    store.step(f, &fake_read_map, &fake_eval_heard, &fake_ensure_index, &w);
    assert(w.read_map_calls == 1);
    assert(w.eval_heard_calls == 2);  // ONLY the two static_hint==0 options were evaluated!

    // Summary with small buffer -> BUFFER_TOO_SMALL + total count 2.
    KilnEntity one_npc = 0;
    assert(store.summary(&sum, &one_npc, 1, &npc_count) == KILN_ERR_BUFFER_TOO_SMALL);
    assert(sum.status == KILN_NPC_DLG_READY && sum.loaded_npcs == 2 && sum.revision == 1 && npc_count == 2);
    assert(one_npc == 101);

    KilnEntity two_npcs[2] = {};
    assert(store.summary(&sum, two_npcs, 2, &npc_count) == KILN_OK);
    assert(two_npcs[0] == 101 && two_npcs[1] == 102);

    // Read NPC 101 with full buffers.
    KilnNpcDialogueOption opts[8]{};
    uint32_t qids[16]{};
    KilnNpcDialogueInfo info{};
    info.size = sizeof info;
    assert(store.read(101, opts, 8, qids, 16, &info) == KILN_OK);
    assert(info.status == KILN_NPC_DLG_READY && info.why == KILN_NPC_DLG_WHY_NONE);
    assert(info.overhead_hint == 3 && info.strongest_option_hint == 1);
    assert(info.eligible_hint_mask == ((1u << 0) | (1u << 1)));
    assert(info.has_quest_conversation == 1 && info.data_indexed == 1);
    assert(info.option_count == 4 && info.quest_id_count == 4);

    assert(opts[0].option_id == kOptBarber && opts[0].hint == 1 && opts[0].static_hint == 1 &&
           opts[0].heard == KILN_NPC_DLG_HEARD_NO && (opts[0].flags & KILN_NPC_DLG_OPT_QUEST) != 0 &&
           opts[0].quest_count == 1 && qids[opts[0].quest_offset] == kQuestBarber);

    assert(opts[1].option_id == kOptMainReq && opts[1].hint == 0 && opts[1].static_hint == 3 &&
           opts[1].heard == KILN_NPC_DLG_HEARD_YES && opts[1].quest_count == 2 &&
           qids[opts[1].quest_offset] == kQuestBarber && qids[opts[1].quest_offset + 1] == kQuestMain);

    assert(opts[2].option_id == kOptProgress && opts[2].heard == KILN_NPC_DLG_HEARD_NO &&
           opts[2].quest_count == 1 && qids[opts[2].quest_offset] == kQuestProgress);

    assert(opts[3].option_id == kOptFlavor && opts[3].heard == KILN_NPC_DLG_HEARD_YES &&
           (opts[3].flags & KILN_NPC_DLG_OPT_QUEST) == 0 && opts[3].quest_count == 0);

    // Buffer-too-small checks on read(): small option_cap, then small quest_cap.
    assert(store.read(101, opts, 2, qids, 16, &info) == KILN_ERR_BUFFER_TOO_SMALL);
    assert(info.option_count == 4 && info.quest_id_count == 4);
    assert(store.read(101, opts, 8, qids, 2, &info) == KILN_ERR_BUFFER_TOO_SMALL);

    // Incomplete NPC 102 -> UNKNOWN / INCOMPLETE.
    assert(store.read(102, opts, 8, qids, 16, &info) == KILN_OK);
    assert(info.status == KILN_NPC_DLG_UNKNOWN && info.why == KILN_NPC_DLG_WHY_INCOMPLETE && info.is_flame == 1);

    // Missing / unloaded NPC 999 -> UNKNOWN / NOT_LOADED.
    assert(store.read(999, opts, 8, qids, 16, &info) == KILN_OK);
    assert(info.status == KILN_NPC_DLG_UNKNOWN && info.why == KILN_NPC_DLG_WHY_NOT_LOADED);

    // Revision stability + heard cache hit at same knowledge_version.
    store.step(f, &fake_read_map, &fake_eval_heard, &fake_ensure_index, &w);
    assert(w.eval_heard_calls == 2);  // cached!
    assert(store.summary(&sum, nullptr, 0, nullptr) == KILN_OK);
    assert(sum.revision == 1);

    // Bumping knowledge_version invalidates heard cache and bumps revision when heard state changes.
    f.version = 11;
    w.heard_answers[kOptProgress] = KILN_NPC_DLG_HEARD_YES;
    store.step(f, &fake_read_map, &fake_eval_heard, &fake_ensure_index, &w);
    assert(w.eval_heard_calls == 4);
    assert(store.read(101, opts, 8, qids, 16, &info) == KILN_OK);
    assert(info.revision == 2 && info.knowledge_version == 11 && opts[2].heard == KILN_NPC_DLG_HEARD_YES);

    // Entity despawn drops it and bumps revision.
    w.records.erase(w.records.begin());  // remove 101
    store.step(f, &fake_read_map, &fake_eval_heard, &fake_ensure_index, &w);
    assert(store.read(101, opts, 8, qids, 16, &info) == KILN_OK);
    assert(info.status == KILN_NPC_DLG_UNKNOWN && info.why == KILN_NPC_DLG_WHY_NOT_LOADED && info.revision == 3);

    // Character switch (local_player changes) drops caches and bumps revision.
    f.local_player = 8;
    w.records = {npc101};
    store.step(f, &fake_read_map, &fake_eval_heard, &fake_ensure_index, &w);
    assert(w.eval_heard_calls == 6);  // heard cache was cleared on character switch!
    assert(store.summary(&sum, nullptr, 0, nullptr) == KILN_OK);
    assert(sum.revision >= 4);

    // World stop drops everything immediately -> NO_WORLD.
    const uint64_t rev_before_stop = sum.revision;
    store.world_stopped(1);
    assert(store.summary(&sum, nullptr, 0, nullptr) == KILN_OK);
    assert(sum.status == KILN_NPC_DLG_NO_WORLD && sum.loaded_npcs == 0 && sum.revision == rev_before_stop + 1);
    assert(store.read(101, opts, 8, qids, 16, &info) == KILN_OK);
    assert(info.status == KILN_NPC_DLG_NO_WORLD);
}

void test_fault_latch() {
    nd::Store store;
    FakeWorld w;
    w.fault_map = true;
    nd::Frame f{};
    f.world = 0x1000;
    f.ui_play = 0x2000;
    f.knowledge = 0x3000;
    f.session = 1;
    f.version_ok = true;
    f.version = 1;
    store.world_started(1);
    store.step(f, &fake_read_map, &fake_eval_heard, &fake_ensure_index, &w);
    assert(store.faulted());

    KilnNpcDialogueSummary sum{};
    sum.size = sizeof sum;
    assert(store.summary(&sum, nullptr, 0, nullptr) == KILN_OK);
    assert(sum.status == KILN_NPC_DLG_OFF && sum.why == KILN_NPC_DLG_WHY_FAULTED);
}

void test_retry_and_mid_read_world_stop() {
    nd::Store store;
    FakeWorld w;
    w.index = make_fixture_index();
    nd::RawNpcRecord npc101{};
    npc101.entity_id = 101;
    npc101.status = nd::kRecordReadyStatus;
    npc101.max_hint = 1;
    npc101.options = {{kOptBarber, 1}};
    w.records = {npc101};

    nd::Frame f{};
    f.world = 0x1000;
    f.ui_play = 0x2000;
    f.knowledge = 0x3000;
    f.session = 1;
    f.local_player = 7;
    f.version_ok = true;
    f.version = 10;

    store.world_started(1);
    store.step(f, &fake_read_map, &fake_eval_heard, &fake_ensure_index, &w);
    KilnNpcDialogueSummary sum{};
    sum.size = sizeof sum;
    assert(store.summary(&sum, nullptr, 0, nullptr) == KILN_OK);
    assert(sum.status == KILN_NPC_DLG_READY && sum.loaded_npcs == 1 && sum.revision == 1);

    // Transient mid-read map mutation returns Retry: must NOT latch faulted, must keep prior snapshot intact.
    w.retry_map = true;
    store.step(f, &fake_read_map, &fake_eval_heard, &fake_ensure_index, &w);
    assert(!store.faulted());
    assert(store.summary(&sum, nullptr, 0, nullptr) == KILN_OK);
    assert(sum.status == KILN_NPC_DLG_READY && sum.loaded_npcs == 1 && sum.revision == 1);

    // Next clean pass recovers immediately and publishes updated options.
    w.retry_map = false;
    w.records[0].options.push_back({kOptFlavor, 0});
    store.step(f, &fake_read_map, &fake_eval_heard, &fake_ensure_index, &w);
    assert(store.summary(&sum, nullptr, 0, nullptr) == KILN_OK);
    assert(sum.status == KILN_NPC_DLG_READY && sum.revision == 2);

    // World stops in the middle of read_map: torn snapshot must be discarded and NO_WORLD reported.
    w.stop_during_read = &store;
    w.stop_session = 1;
    f.version = 11;
    store.step(f, &fake_read_map, &fake_eval_heard, &fake_ensure_index, &w);
    assert(!store.faulted());
    assert(store.summary(&sum, nullptr, 0, nullptr) == KILN_OK);
    assert(sum.status == KILN_NPC_DLG_NO_WORLD && sum.loaded_npcs == 0);
}

void test_concurrent_reads_and_steps() {
    nd::Store store;
    FakeWorld w;
    w.index = make_fixture_index();
    nd::RawNpcRecord rec{};
    rec.entity_id = 42;
    rec.status = nd::kRecordReadyStatus;
    rec.max_hint = 1;
    rec.options = {{kOptBarber, 1}, {kOptFlavor, 0}};
    w.records = {rec};

    store.world_started(1);
    std::atomic<bool> stop{false};
    std::thread reader([&] {
        KilnNpcDialogueSummary sum{};
        sum.size = sizeof sum;
        KilnNpcDialogueInfo info{};
        info.size = sizeof info;
        KilnNpcDialogueOption opts[4]{};
        uint32_t qids[8]{};
        while (!stop.load(std::memory_order_acquire)) {
            (void)store.summary(&sum, nullptr, 0, nullptr);
            (void)store.read(42, opts, 4, qids, 8, &info);
        }
    });

    nd::Frame f{};
    f.world = 0x1000;
    f.ui_play = 0x2000;
    f.knowledge = 0x3000;
    f.session = 1;
    f.local_player = 1;
    f.version_ok = true;
    for (uint32_t v = 1; v <= 80; ++v) {
        f.version = v;
        w.records[0].options[0].live_hint = static_cast<uint8_t>(v & 1);
        store.step(f, &fake_read_map, &fake_eval_heard, &fake_ensure_index, &w);
    }
    stop.store(true, std::memory_order_release);
    reader.join();
}

}  // namespace

int main() {
    quest_fixture::use();
    test_data_index();
    test_store_lifecycle_and_reads();
    test_fault_latch();
    test_retry_and_mid_read_world_stop();
    test_concurrent_reads_and_steps();
    std::printf("local_npc_dialogue_test: PASS\n");
    return 0;
}
