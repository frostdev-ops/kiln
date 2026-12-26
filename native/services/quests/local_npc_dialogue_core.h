// SPDX-License-Identifier: MIT
// Read-only client per-NPC dialogue snapshot (1.0, kiln#435), game-free:
//   - DialogueDataIndex: static optionId -> { static_hint, quest_ids[] } computed from JournalRegistryResource,
//     GameKnowledgeQueryResourceDb, and TemplateResource (NpcDialog) blobs using qb::Layout (zero hardcoded offsets).
//   - DialogueStore: thread-safe snapshot of loaded NPCs' eligible dialogue options and overhead hints read from
//     ui_dialog's record map in G38UiPlayData at each client Post step, with per-knowledge-version heard caching,
//     revision stability, and full cache invalidation on world/character/entity changes.
#pragma once
#include <algorithm>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "kiln_knowledge.h"
#include "questbuild.h"

namespace kiln::knowledge::npc_dialogue {

// Bounds guarding reads of game memory and data blobs (Kiln's own safety caps, not game capacities).
inline constexpr uint32_t kMaxLoadedNpcs = 1024;
inline constexpr uint32_t kMaxOptionsPerNpc = 256;
inline constexpr uint32_t kMaxMapCap = 65536;
inline constexpr uint32_t kMaxQueryExpandDepth = 8;
inline constexpr uint32_t kMaxQueryExpandNodes = 256;
// kiln-game-value: not a game value: Kiln's own fault sentinel in eval_heard (KILN_NPC_DLG_HEARD_* are 0..2)
inline constexpr uint8_t kEvalFault = 0xff;
// ui_dialog stores 2 in NpcDialogRecord.status (+0) when every option evaluated cleanly, 1 on incomplete evaluation.
inline constexpr uint32_t kRecordReadyStatus = 2;

// Sigdb-captured offsets for G38UiPlayData's dialog record map and NpcDialogRecord (all initialized invalid; filled
// from api->constant in local_npc_dialogue.cpp).
struct MapLayout {
    int64_t play_map = -1;
    int64_t map_bits = -1;
    int64_t map_cap = -1;
    int64_t map_keys = -1;
    int64_t map_values = -1;
    int64_t map_count = -1;
    int64_t rec_size = -1;
    int64_t rec_status = -1;
    int64_t rec_is_flame = -1;
    int64_t rec_options_list = -1;
    int64_t rec_options_count = -1;
    int64_t rec_max_hint = -1;
    int64_t entry_size = -1;
    int64_t entry_line = -1;
    int64_t entry_hint = -1;
    int64_t eval_not_found = -1;

    bool sane() const {
        if (play_map <= 0 || map_bits < 0 || map_cap < 0 || map_keys < 0 || map_values < 0 || map_count < 0)
            return false;
        // kiln-game-value: not a game value: Kiln's sanity bounds on sigdb-captured record/entry sizes
        if (rec_size < 256 || rec_size > 1048576) return false;
        if (rec_status < 0 || rec_status + 4 > rec_size) return false;
        if (rec_is_flame < 0 || rec_is_flame + 1 > rec_size) return false;
        if (rec_options_list < 0 || rec_options_list + 8 > rec_size) return false;
        if (rec_options_count < 0 || rec_options_count + 8 > rec_size) return false;
        if (rec_max_hint < 0 || rec_max_hint + 1 > rec_size) return false;
        if (entry_size < 16 || entry_size > 8192) return false;
        if (entry_line < 0 || entry_line + 4 > entry_size) return false;
        if (entry_hint < 0 || entry_hint + 1 > entry_size) return false;
        if (eval_not_found < 1 || eval_not_found > 255) return false;
        return true;
    }
};

// Optional reflected layout for GameKnowledgeQueryResourceBase.actions (read by name from kiln.types).
struct QueryActionLayout {
    uint32_t actions_off = 0;  // offset of BlobArray<Action> in GameKnowledgeQueryResourceBase
    uint32_t action_size = 0;  // sizeof(Action)
    uint32_t action_type = 0;  // offset of Action.type
    uint32_t action_query = 0; // offset of Action.query (KnowledgeQueryData)
    uint8_t kind_knowledge = 0;
    uint8_t kind_query = 0;
    uint8_t kind_dialog = 0;
    bool has_kind_knowledge = false;
    bool has_kind_query = false;
    bool has_kind_dialog = false;

    bool valid(const qb::Layout& L) const {
        return L.has(qb::kPartQueries) && L.query_ok() && actions_off > 0 && action_size > 0 &&
               actions_off + L.blob_count + 4 <= L.qres_size && action_type + 1 <= action_size &&
               action_query + L.query_size <= action_size && has_kind_knowledge && has_kind_query;
    }
};

// ---- Data-driven quest association index (JournalRegistry + QueryDb + NpcDialog templates) ----

struct OptionMeta {
    uint8_t static_hint = KILN_NPC_DLG_STATIC_HINT_UNKNOWN;
    std::vector<uint32_t> quest_ids;  // sorted unique JournalQuestResource.entryId values
};

class DialogueDataIndex {
public:
    bool built() const { return built_; }
    size_t option_count() const { return options_.size(); }

    void clear() {
        built_ = false;
        query_knowledge_.clear();
        query_nested_.clear();
        quests_by_knowledge_.clear();
        quests_by_query_.clear();
        options_.clear();
    }

    // Step 1 (optional): index GameKnowledgeQueryResourceDb so named (Extern) queries expand to referenced knowledge
    // ids and nested queries.
    void add_query_db(const qb::Layout& L, const QueryActionLayout& A, const uint8_t* bytes, size_t len) {
        if (!bytes || !L.has(qb::kPartQueries) || !L.blob_count) return;
        size_t q_at = 0;
        uint32_t q_n = 0;
        if (!blob_arr(L, bytes, len, L.qdb_queries, &q_at, &q_n) || q_n > 100000) return;
        const bool read_actions = A.valid(L);
        for (uint32_t i = 0; i < q_n; ++i) {
            const size_t e = q_at + static_cast<size_t>(i) * L.qres_size;
            if (e + L.qres_size > len) break;
            const uint32_t qid = rd32(bytes + e + L.qres_id);
            if (!qid) continue;
            const uint32_t direct_kid = rd32(bytes + e + L.qres_knowledge);
            if (direct_kid) query_knowledge_[qid].push_back(direct_kid);
            if (!read_actions) continue;
            size_t a_at = 0;
            uint32_t a_n = 0;
            if (!blob_arr(L, bytes, len, e + A.actions_off, &a_at, &a_n) || a_n > 4096) continue;
            for (uint32_t k = 0; k < a_n; ++k) {
                const size_t ae = a_at + static_cast<size_t>(k) * A.action_size;
                if (ae + A.action_size > len) break;
                const uint8_t kind = bytes[ae + A.action_type];
                qb::Query q{};
                if (!qb::decode_query(L, bytes + ae + A.action_query, &q) || !q.id) continue;
                if (kind == A.kind_knowledge || (A.has_kind_dialog && kind == A.kind_dialog)) {
                    if (q.type == qb::kQueryExtern) query_nested_[qid].push_back(q.id);
                    else query_knowledge_[qid].push_back(q.id);
                } else if (kind == A.kind_query) {
                    query_nested_[qid].push_back(q.id);
                }
            }
        }
    }

    // Step 2: index JournalRegistryResource (every quest step's visible, done, and progressStepsRequirement queries).
    bool add_journal(const qb::Layout& L, const uint8_t* bytes, size_t len) {
        if (!bytes || !L.has(qb::kPartJournal) || !L.query_ok() || !L.blob_count) return false;
        size_t q_at = 0;
        uint32_t q_n = 0;
        if (!blob_arr(L, bytes, len, L.journal_quests, &q_at, &q_n) || q_n > 4096) return false;
        for (uint32_t i = 0; i < q_n; ++i) {
            const size_t qe = q_at + static_cast<size_t>(i) * L.quest_size;
            if (qe + L.quest_size > len) break;
            const uint32_t quest_id = rd32(bytes + qe + L.quest_entry_id);
            if (!quest_id) continue;
            size_t s_at = 0;
            uint32_t s_n = 0;
            if (!blob_arr(L, bytes, len, qe + L.quest_entries, &s_at, &s_n) || s_n > 256) continue;
            for (uint32_t k = 0; k < s_n; ++k) {
                const size_t se = s_at + static_cast<size_t>(k) * L.step_size;
                if (se + L.step_size > len) break;
                record_step_query(L, bytes + se + L.step_visible, quest_id);
                record_step_query(L, bytes + se + L.step_done, quest_id);
                size_t p_at = 0;
                uint32_t p_n = 0;
                if (blob_arr(L, bytes, len, se + L.step_progress, &p_at, &p_n) && p_n <= 64) {
                    for (uint32_t p = 0; p < p_n; ++p) {
                        const size_t pe = p_at + static_cast<size_t>(p) * L.query_size;
                        if (pe + L.query_size > len) break;
                        record_step_query(L, bytes + pe, quest_id);
                    }
                }
            }
        }
        for (auto& [_, v] : quests_by_knowledge_) sort_unique(v);
        for (auto& [_, v] : quests_by_query_) sort_unique(v);
        return true;
    }

    // Step 3: index each ecs::TemplateResource that carries an NpcDialog component.
    void add_template(const qb::Layout& L, const uint8_t* bytes, size_t len) {
        if (!bytes || !L.has(qb::kPartTemplates | qb::kPartLines) || !L.blob_count) return;
        if (len < L.tpl_size) return;
        uint32_t comp_size = 0;
        const size_t comp = qb::template_component(bytes, len, qb::kCompNpcDialog, &comp_size);
        if (!comp || comp_size < L.dialog_size || comp + L.dialog_size > len) return;
        const size_t dlg = comp + L.dialog_resource;
        size_t o_at = 0;
        uint32_t o_n = 0;
        if (!blob_arr(L, bytes, len, dlg + L.dlg_options, &o_at, &o_n) || o_n > 2048) return;
        for (uint32_t i = 0; i < o_n; ++i) {
            const size_t oe = o_at + static_cast<size_t>(i) * L.option_size;
            if (oe + L.option_size > len) break;
            const uint32_t option_id = rd32(bytes + oe + L.line_id);
            if (!option_id) continue;
            const uint8_t hint = bytes[oe + L.line_hint];
            auto& meta = options_[option_id];
            if (meta.static_hint == KILN_NPC_DLG_STATIC_HINT_UNKNOWN || hint > meta.static_hint)
                meta.static_hint = hint <= 3 ? hint : 0;

            // 1. Option's own heard knowledge id referenced by a journal quest step.
            append_quests(quests_by_knowledge_, option_id, meta.quest_ids);

            // 2. Option's knowledgeRequirement (direct knowledge or named Extern query + expanded refs).
            qb::Query req{};
            if (qb::decode_query(L, bytes + oe + L.line_requirement, &req) && req.id) {
                if (req.type == qb::kQueryExtern) {
                    append_quests(quests_by_query_, req.id, meta.quest_ids);
                    std::vector<uint32_t> kids, qids;
                    expand_query(req.id, kids, qids);
                    for (uint32_t q : qids) append_quests(quests_by_query_, q, meta.quest_ids);
                    for (uint32_t k : kids) append_quests(quests_by_knowledge_, k, meta.quest_ids);
                } else {
                    append_quests(quests_by_knowledge_, req.id, meta.quest_ids);
                }
            }

            // 3. Option's knowledgeUnlockOperations (knowledge set when the player picks this option).
            size_t op_at = 0;
            uint32_t op_n = 0;
            if (blob_arr(L, bytes, len, oe + L.line_ops, &op_at, &op_n) && op_n <= 256) {
                for (uint32_t k = 0; k < op_n; ++k) {
                    const size_t ope = op_at + static_cast<size_t>(k) * L.op_size;
                    if (ope + L.op_size > len) break;
                    const uint32_t kid = rd32(bytes + ope + L.op_id);
                    if (kid) append_quests(quests_by_knowledge_, kid, meta.quest_ids);
                }
            }
            sort_unique(meta.quest_ids);
        }
    }

    void finish() {
        built_ = true;
        // Release intermediate query/quest reverse maps; only options_ is queried at runtime.
        query_knowledge_.clear();
        query_nested_.clear();
        quests_by_knowledge_.clear();
        quests_by_query_.clear();
    }

    const OptionMeta* find(uint32_t option_id) const {
        const auto it = options_.find(option_id);
        return it == options_.end() ? nullptr : &it->second;
    }

private:
    static uint32_t rd32(const uint8_t* p) {
        uint32_t v = 0;
        std::memcpy(&v, p, 4);
        return v;
    }

    static bool blob_arr(const qb::Layout& L, const uint8_t* bytes, size_t len, size_t field, size_t* at, uint32_t* n) {
        if (field + L.blob_count + 4 > len) return false;
        const int32_t rel = static_cast<int32_t>(rd32(bytes + field));
        const uint32_t count = rd32(bytes + field + L.blob_count);
        *n = count;
        if (count == 0) {
            *at = 0;
            return true;
        }
        const int64_t pos = static_cast<int64_t>(field) + rel;
        if (pos < 0 || static_cast<size_t>(pos) > len) return false;
        *at = static_cast<size_t>(pos);
        return true;
    }

    static void sort_unique(std::vector<uint32_t>& v) {
        std::sort(v.begin(), v.end());
        v.erase(std::unique(v.begin(), v.end()), v.end());
    }

    static void append_quests(const std::unordered_map<uint32_t, std::vector<uint32_t>>& map, uint32_t key,
                              std::vector<uint32_t>& dst) {
        const auto it = map.find(key);
        if (it != map.end()) dst.insert(dst.end(), it->second.begin(), it->second.end());
    }

    void expand_query(uint32_t root_qid, std::vector<uint32_t>& out_kids, std::vector<uint32_t>& out_qids) const {
        std::unordered_set<uint32_t> seen;
        std::vector<std::pair<uint32_t, uint32_t>> stack;
        stack.emplace_back(root_qid, 0u);
        seen.insert(root_qid);
        while (!stack.empty() && seen.size() < kMaxQueryExpandNodes) {
            const auto [qid, depth] = stack.back();
            stack.pop_back();
            if (const auto kit = query_knowledge_.find(qid); kit != query_knowledge_.end())
                out_kids.insert(out_kids.end(), kit->second.begin(), kit->second.end());
            if (depth >= kMaxQueryExpandDepth) continue;
            if (const auto nit = query_nested_.find(qid); nit != query_nested_.end()) {
                for (uint32_t child : nit->second) {
                    if (child && seen.insert(child).second) {
                        out_qids.push_back(child);
                        stack.emplace_back(child, depth + 1);
                    }
                }
            }
        }
    }

    void record_step_query(const qb::Layout& L, const uint8_t* raw_query, uint32_t quest_id) {
        qb::Query q{};
        if (!qb::decode_query(L, raw_query, &q) || !q.id) return;
        if (q.type == qb::kQueryExtern) {
            quests_by_query_[q.id].push_back(quest_id);
            std::vector<uint32_t> kids, qids;
            expand_query(q.id, kids, qids);
            for (uint32_t nested : qids) quests_by_query_[nested].push_back(quest_id);
            for (uint32_t kid : kids) quests_by_knowledge_[kid].push_back(quest_id);
        } else {
            quests_by_knowledge_[q.id].push_back(quest_id);
        }
    }

    bool built_ = false;
    std::unordered_map<uint32_t, std::vector<uint32_t>> query_knowledge_;
    std::unordered_map<uint32_t, std::vector<uint32_t>> query_nested_;
    std::unordered_map<uint32_t, std::vector<uint32_t>> quests_by_knowledge_;
    std::unordered_map<uint32_t, std::vector<uint32_t>> quests_by_query_;
    std::unordered_map<uint32_t, OptionMeta> options_;
};

// ---- Live client snapshot store (game-free) ----

struct Frame {
    uint32_t why_off = KILN_NPC_DLG_WHY_NONE;
    uintptr_t world = 0;
    uintptr_t ui_play = 0;
    uintptr_t knowledge = 0;
    uint32_t session = 0;
    uint32_t local_player = 0;
    bool version_ok = false;
    uint32_t version = 0;

    bool same_world(const Frame& o) const {
        return world == o.world && ui_play == o.ui_play && knowledge == o.knowledge && session == o.session &&
               local_player == o.local_player;
    }
    bool operator==(const Frame&) const = default;
};

struct RawOption {
    uint32_t option_id = 0;
    uint8_t live_hint = 0;
    bool operator==(const RawOption&) const = default;
};

struct RawNpcRecord {
    uint32_t entity_id = 0;
    uint32_t status = 0;  // 2 = evaluated cleanly, 1 = incomplete
    uint8_t is_flame = 0;
    uint8_t max_hint = 0;
    std::vector<RawOption> options;

    bool operator==(const RawNpcRecord&) const = default;
};

struct PublishedOption {
    uint32_t option_id = 0;
    uint8_t hint = 0;
    uint8_t static_hint = KILN_NPC_DLG_STATIC_HINT_UNKNOWN;
    uint8_t heard = KILN_NPC_DLG_HEARD_UNKNOWN;
    uint8_t flags = 0;
    std::vector<uint32_t> quest_ids;

    bool operator==(const PublishedOption&) const = default;
};

struct PublishedNpc {
    uint32_t entity_id = 0;
    bool ready = false;  // true when ui_dialog record.status == 2
    uint8_t overhead_hint = 0;
    uint8_t strongest_option_hint = 0;
    uint8_t eligible_hint_mask = 0;
    uint8_t is_flame = 0;
    uint8_t has_quest_conversation = 0;
    std::vector<PublishedOption> options;

    bool operator==(const PublishedNpc&) const = default;
};

enum class ReadMapStatus : uint8_t {
    Ok = 0,
    Fault = 1,
    Retry = 2,
};

class Store {
public:
    using SampleFn = Frame (*)(void* user);
    using ReadMapFn = ReadMapStatus (*)(uintptr_t ui_play, std::vector<RawNpcRecord>& out, void* user);
    using EvalHeardFn = uint8_t (*)(uintptr_t knowledge, uint32_t option_id, void* user);
    using EnsureIndexFn = std::shared_ptr<const DialogueDataIndex> (*)(void* user);

    void set_off(uint32_t why) {
        std::lock_guard lk(mu_);
        off_locked(why);
    }

    bool active() const { return active_.load(std::memory_order_acquire); }
    bool faulted() const { return faulted_.load(std::memory_order_acquire); }
    uint64_t world_epoch() const { return world_epoch_.load(std::memory_order_acquire); }

    void world_started(uint32_t session) {
        std::lock_guard lk(mu_);
        if (!session || session <= lifecycle_session_) return;
        lifecycle_session_ = session;
        stopped_ = false;
        reset_world_locked();
    }

    void world_stopped(uint32_t session = 0) {
        std::lock_guard lk(mu_);
        if (session && session < lifecycle_session_) return;
        if (stopped_ && (!session || session == lifecycle_session_)) return;
        if (session) lifecycle_session_ = session;
        stopped_ = true;
        stopped_session_ = session ? session : frame_.session;
        reset_world_locked();
    }

    bool client_session(uint32_t& session) const {
        std::lock_guard lk(mu_);
        session = lifecycle_session_;
        return !stopped_ && why_off_ == KILN_NPC_DLG_WHY_NONE;
    }

    void refresh_session(Frame (*poll)() noexcept) {
        const uintptr_t pub_world = published_world_.load(std::memory_order_acquire);
        if (!pub_world) return;
        const auto epoch = world_epoch_.load(std::memory_order_acquire);
        const uint32_t pub_session = published_session_.load(std::memory_order_acquire);
        const uint32_t pub_player = published_player_.load(std::memory_order_acquire);
        const auto now = poll();
        if (pub_world == now.world && pub_session == now.session &&
            (!now.local_player || !pub_player || pub_player == now.local_player))
            return;
        std::lock_guard lk(mu_);
        if (epoch == world_epoch_.load(std::memory_order_relaxed) && frame_.world &&
            (frame_.world != now.world || frame_.session != now.session ||
             (now.local_player && frame_.local_player && frame_.local_player != now.local_player))) {
            reset_world_locked();
        }
    }

    // Called from client Post step. Does zero work until a caller asks via summary() or read().
    void post(SampleFn sample, ReadMapFn read_map, EvalHeardFn eval_heard, EnsureIndexFn ensure_index, void* user) {
        if (!active() || faulted()) return;
        step_impl(nullptr, sample, read_map, eval_heard, ensure_index, user);
    }

    // Direct step for host unit tests (supplies an explicit Frame).
    void step(const Frame& source, ReadMapFn read_map, EvalHeardFn eval_heard, EnsureIndexFn ensure_index, void* user) {
        active_.store(true, std::memory_order_release);
        if (faulted()) return;
        step_impl(&source, nullptr, read_map, eval_heard, ensure_index, user);
    }

    KilnResult summary(KilnNpcDialogueSummary* out, KilnEntity* out_npcs, uint32_t cap, uint32_t* out_count) {
        if (!out || out->size < sizeof(KilnNpcDialogueSummary) || (cap && !out_npcs)) return KILN_ERR_INVALID_ARGUMENT;
        active_.store(true, std::memory_order_release);
        std::lock_guard lk(mu_);
        const uint32_t sz = out->size;
        std::memset(out, 0, sizeof(KilnNpcDialogueSummary));
        out->size = sz;
        out->status = aggregate_status_locked();
        out->why = why_off_;
        out->loaded_npcs = static_cast<uint32_t>(npcs_.size());
        out->knowledge_version = published_version_;
        out->revision = revision_;
        const uint32_t total = static_cast<uint32_t>(npcs_.size());
        if (out_count) *out_count = total;
        if (cap && out_npcs) {
            uint32_t i = 0;
            for (const auto& [id, _] : npcs_) {
                if (i >= cap) break;
                out_npcs[i++] = id;
            }
            if (cap < total) return KILN_ERR_BUFFER_TOO_SMALL;
        }
        return KILN_OK;
    }

    KilnResult read(KilnEntity npc, KilnNpcDialogueOption* options, uint32_t option_cap, uint32_t* quest_ids,
                    uint32_t quest_cap, KilnNpcDialogueInfo* out) {
        if (!out || out->size < sizeof(KilnNpcDialogueInfo) || !npc || (option_cap && !options) ||
            (quest_cap && !quest_ids))
            return KILN_ERR_INVALID_ARGUMENT;
        active_.store(true, std::memory_order_release);
        std::lock_guard lk(mu_);
        const uint32_t sz = out->size;
        std::memset(out, 0, sizeof(KilnNpcDialogueInfo));
        out->size = sz;
        out->npc = npc;
        out->revision = revision_;
        out->knowledge_version = published_version_;
        out->data_indexed = data_indexed_ ? 1 : 0;

        const uint32_t agg = aggregate_status_locked();
        if (agg != KILN_NPC_DLG_READY) {
            out->status = agg;
            out->why = why_off_;
            return KILN_OK;
        }
        const auto it = npcs_.find(npc);
        if (it == npcs_.end()) {
            out->status = KILN_NPC_DLG_UNKNOWN;
            out->why = KILN_NPC_DLG_WHY_NOT_LOADED;
            return KILN_OK;
        }
        const PublishedNpc& rec = it->second;
        if (!rec.ready) {
            out->status = KILN_NPC_DLG_UNKNOWN;
            out->why = KILN_NPC_DLG_WHY_INCOMPLETE;
            out->is_flame = rec.is_flame;
            return KILN_OK;
        }
        out->status = KILN_NPC_DLG_READY;
        out->why = KILN_NPC_DLG_WHY_NONE;
        out->overhead_hint = rec.overhead_hint;
        out->strongest_option_hint = rec.strongest_option_hint;
        out->eligible_hint_mask = rec.eligible_hint_mask;
        out->is_flame = rec.is_flame;
        out->has_quest_conversation = rec.has_quest_conversation;
        out->option_count = static_cast<uint32_t>(rec.options.size());

        uint32_t total_quests = 0;
        for (const auto& o : rec.options) total_quests += static_cast<uint32_t>(o.quest_ids.size());
        out->quest_id_count = total_quests;

        uint32_t q_written = 0;
        const uint32_t copy_opts = std::min<uint32_t>(option_cap, out->option_count);
        for (uint32_t i = 0; i < copy_opts; ++i) {
            const PublishedOption& src = rec.options[i];
            KilnNpcDialogueOption& dst = options[i];
            dst.option_id = src.option_id;
            dst.hint = src.hint;
            dst.static_hint = src.static_hint;
            dst.heard = src.heard;
            dst.flags = src.flags;
            dst.quest_offset = q_written;
            uint32_t copied = 0;
            if (quest_ids && q_written < quest_cap) {
                const uint32_t avail = quest_cap - q_written;
                copied = std::min<uint32_t>(avail, static_cast<uint32_t>(src.quest_ids.size()));
                if (copied) std::memcpy(quest_ids + q_written, src.quest_ids.data(), copied * sizeof(uint32_t));
                q_written += copied;
            }
            dst.quest_count = static_cast<uint32_t>(src.quest_ids.size());
        }
        if ((option_cap && option_cap < out->option_count) || (quest_cap && quest_cap < out->quest_id_count))
            return KILN_ERR_BUFFER_TOO_SMALL;
        return KILN_OK;
    }

private:
    void step_impl(const Frame* source, SampleFn sample, ReadMapFn read_map, EvalHeardFn eval_heard,
                   EnsureIndexFn ensure_index, void* user) {
        if (stepping_.exchange(true, std::memory_order_acq_rel)) return;
        struct Guard {
            std::atomic<bool>& s;
            ~Guard() { s.store(false, std::memory_order_release); }
        } guard{stepping_};

        const uint64_t before_epoch = world_epoch_.load(std::memory_order_acquire);
        Frame f;
        try {
            f = source ? *source : sample(user);
        } catch (...) {
            set_off(KILN_NPC_DLG_WHY_FAULTED);
            return;
        }
        {
            std::lock_guard lk(mu_);
            if (before_epoch != world_epoch_.load(std::memory_order_relaxed) && f.why_off == KILN_NPC_DLG_WHY_NONE)
                return;
            if (!observe_locked(f)) return;
        }
        const uint64_t epoch = world_epoch_.load(std::memory_order_acquire);

        std::shared_ptr<const DialogueDataIndex> index;
        try {
            if (ensure_index) index = ensure_index(user);
        } catch (...) {
            index.reset();
        }

        scratch_raw_.clear();
        try {
            const ReadMapStatus st = read_map(f.ui_play, scratch_raw_, user);
            if (st == ReadMapStatus::Retry) return;
            if (st != ReadMapStatus::Ok) {
                set_off(KILN_NPC_DLG_WHY_FAULTED);
                return;
            }
        } catch (...) {
            set_off(KILN_NPC_DLG_WHY_FAULTED);
            return;
        }

        if (world_epoch_.load(std::memory_order_acquire) != epoch) return;

        const bool indexed = index && index->built();
        // Steady-state fast path: when the dialog map records, knowledge version, index availability, and world epoch
        // are identical to the last committed pass, verify post-read world consistency and skip rebuilding the map.
        if (has_last_raw_ && last_epoch_ == epoch && last_version_ == f.version && last_indexed_ == indexed &&
            scratch_raw_ == last_raw_) {
            if (sample) {
                try {
                    const Frame after = sample(user);
                    if (after.why_off == KILN_NPC_DLG_WHY_FAULTED) set_off(KILN_NPC_DLG_WHY_FAULTED);
                } catch (...) {
                    set_off(KILN_NPC_DLG_WHY_FAULTED);
                }
            }
            return;
        }

        // Refresh heard cache only when knowledge_version or world epoch moved.
        if (heard_cache_epoch_ != epoch || heard_cache_version_ != f.version) {
            heard_cache_.clear();
            heard_cache_epoch_ = epoch;
            heard_cache_version_ = f.version;
        }

        std::map<uint32_t, PublishedNpc> next;
        try {
            for (const RawNpcRecord& r : scratch_raw_) {
                if (!r.entity_id) continue;
                PublishedNpc pn;
                pn.entity_id = r.entity_id;
                pn.ready = (r.status == kRecordReadyStatus);
                pn.is_flame = r.is_flame ? 1 : 0;
                if (pn.ready) {
                    pn.overhead_hint = r.max_hint <= 3 ? r.max_hint : 0;
                    pn.options.reserve(r.options.size());
                    for (const RawOption& ro : r.options) {
                        PublishedOption po;
                        po.option_id = ro.option_id;
                        po.hint = ro.live_hint <= 3 ? ro.live_hint : 0;
                        if (index) {
                            if (const OptionMeta* m = index->find(ro.option_id)) {
                                po.static_hint = m->static_hint;
                                po.quest_ids = m->quest_ids;
                            }
                        }
                        if (!po.quest_ids.empty()) {
                            po.flags |= KILN_NPC_DLG_OPT_QUEST;
                            pn.has_quest_conversation = 1;
                        }
                        if (po.static_hint != KILN_NPC_DLG_STATIC_HINT_UNKNOWN && po.static_hint != 0) {
                            po.heard = po.hint == 0 ? KILN_NPC_DLG_HEARD_YES : KILN_NPC_DLG_HEARD_NO;
                        } else if (eval_heard && f.knowledge) {
                            const auto hit = heard_cache_.find(ro.option_id);
                            if (hit != heard_cache_.end()) {
                                po.heard = hit->second;
                            } else {
                                const uint8_t h = eval_heard(f.knowledge, ro.option_id, user);
                                if (h == kEvalFault) {
                                    set_off(KILN_NPC_DLG_WHY_FAULTED);
                                    return;
                                }
                                po.heard = h <= static_cast<uint8_t>(KILN_NPC_DLG_HEARD_YES)
                                               ? h
                                               : static_cast<uint8_t>(KILN_NPC_DLG_HEARD_UNKNOWN);
                                heard_cache_.emplace(ro.option_id, po.heard);
                            }
                        }
                        if (po.hint > pn.strongest_option_hint) pn.strongest_option_hint = po.hint;
                        pn.eligible_hint_mask |= static_cast<uint8_t>(1u << po.hint);
                        pn.options.push_back(std::move(po));
                    }
                }
                next.emplace(pn.entity_id, std::move(pn));
            }
        } catch (...) {
            return;
        }

        // Re-sample before committing so a mid-step world stop or knowledge change never publishes a torn snapshot.
        Frame after = f;
        if (sample) {
            try {
                after = sample(user);
            } catch (...) {
                set_off(KILN_NPC_DLG_WHY_FAULTED);
                return;
            }
        }

        {
            std::lock_guard lk(mu_);
            if (after.why_off == KILN_NPC_DLG_WHY_FAULTED) {
                off_locked(KILN_NPC_DLG_WHY_FAULTED);
                return;
            }
            if (world_epoch_.load(std::memory_order_relaxed) != epoch || !after.same_world(f) ||
                after.version != f.version || !after.version_ok)
                return;

            const bool changed = !has_pass_ || data_indexed_ != indexed || npcs_ != next;
            has_pass_ = true;
            data_indexed_ = indexed;
            published_version_ = f.version;
            if (changed) {
                npcs_ = std::move(next);
                ++revision_;
            }
        }
        last_raw_.swap(scratch_raw_);
        last_epoch_ = epoch;
        last_version_ = f.version;
        last_indexed_ = indexed;
        has_last_raw_ = true;
    }

    void reset_world_locked() {
        frame_ = {};
        published_world_.store(0, std::memory_order_release);
        published_session_.store(0, std::memory_order_release);
        published_player_.store(0, std::memory_order_release);
        world_epoch_.fetch_add(1, std::memory_order_acq_rel);
        const bool had_data = has_pass_ || !npcs_.empty();
        npcs_.clear();
        has_pass_ = false;
        published_version_ = 0;
        if (had_data) ++revision_;
    }

    void off_locked(uint32_t why) {
        if (why_off_ == KILN_NPC_DLG_WHY_FAULTED) return;
        why_off_ = why;
        if (why == KILN_NPC_DLG_WHY_FAULTED) faulted_.store(true, std::memory_order_release);
        reset_world_locked();
    }

    bool observe_locked(const Frame& f) {
        if (f.why_off != KILN_NPC_DLG_WHY_NONE) off_locked(f.why_off);
        if (why_off_ != KILN_NPC_DLG_WHY_NONE) return false;
        if (lifecycle_session_ && (stopped_ || f.session != lifecycle_session_)) return false;
        if (stopped_ && (!f.session || f.session == stopped_session_)) return false;
        stopped_ = false;
        if (!frame_.same_world(f) || frame_.version_ok != f.version_ok) reset_world_locked();
        frame_ = f;
        published_world_.store(f.world, std::memory_order_release);
        published_session_.store(f.session, std::memory_order_release);
        published_player_.store(f.local_player, std::memory_order_release);
        return f.world && f.ui_play && f.knowledge && f.version_ok;
    }

    uint32_t aggregate_status_locked() const {
        if (why_off_ != KILN_NPC_DLG_WHY_NONE) return KILN_NPC_DLG_OFF;
        if (!frame_.world) return KILN_NPC_DLG_NO_WORLD;
        if (!has_pass_) return KILN_NPC_DLG_LOADING;
        return KILN_NPC_DLG_READY;
    }

    mutable std::mutex mu_;
    std::atomic<bool> active_{false};
    std::atomic<bool> faulted_{false};
    std::atomic<bool> stepping_{false};
    std::atomic<uint64_t> world_epoch_{1};
    std::atomic<uintptr_t> published_world_{0};
    std::atomic<uint32_t> published_session_{0};
    std::atomic<uint32_t> published_player_{0};

    uint32_t why_off_ = KILN_NPC_DLG_WHY_NONE;
    uint32_t lifecycle_session_ = 0;
    uint32_t stopped_session_ = 0;
    bool stopped_ = false;
    bool has_pass_ = false;
    bool data_indexed_ = false;
    uint32_t published_version_ = 0;
    uint64_t revision_ = 0;
    Frame frame_{};
    std::map<uint32_t, PublishedNpc> npcs_;

    // Post-thread-only scratch & per-version heard cache (only touched inside stepping_ guard).
    uint64_t heard_cache_epoch_ = 0;
    uint32_t heard_cache_version_ = 0;
    std::unordered_map<uint32_t, uint8_t> heard_cache_;
    std::vector<RawNpcRecord> scratch_raw_;
    std::vector<RawNpcRecord> last_raw_;
    uint64_t last_epoch_ = 0;
    uint32_t last_version_ = 0;
    bool last_indexed_ = false;
    bool has_last_raw_ = false;
};

}  // namespace kiln::knowledge::npc_dialogue
