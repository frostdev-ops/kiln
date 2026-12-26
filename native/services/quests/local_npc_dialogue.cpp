// SPDX-License-Identifier: MIT
// gate: binder playerState (client read-only per-NPC dialogue snapshot: reads G38UiPlayData's dialog record map and G38Knowledge; nothing written or sent)
// Read-only per-NPC quest dialogue snapshot on the client (1.0, kiln#435):
//   - Reads ui_dialog's per-NPC record map inside the client world's G38UiPlayData singleton on client Post
//     (feature quests.local_npc_dialogue). Zero hooks, nothing written to game memory, nothing sent to the server.
//   - Evaluates "heard" via static_hint != 0 ? (live_hint == 0) : LocalQueryEval (mode 0 Shared && mode 2 Personal),
//     cached per client knowledge version.
//   - Indexes JournalRegistryResource, GameKnowledgeQueryResourceDb, and NpcDialog templates lazily via kiln.assets
//     and kiln.types (qb::Layout) to determine which journal quest(s) each option is tied to.
//   - Drops all caches on world stop/start, session change, character switch, and entity despawn.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <bit>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <vector>

#include "game_functions/quests.g.h"
#include "kiln_game_enum.hpp"
#include "knowledge_internal.h"
#include "local_npc_dialogue_core.h"
#include "questbuild.h"
#include "services/kiln_assets.h"
#include "services/kiln_caps.h"
#include "services/kiln_client.h"
#include "services/kiln_types.h"

namespace kiln::knowledge {
namespace {

namespace gf = kiln::gate::functions;
namespace nd = kiln::knowledge::npc_dialogue;

constexpr char kKnowledgeName[] = "G38Knowledge";
constexpr char kUiPlayName[] = "G38UiPlayData";
constexpr char kQueryDbTypeName[] = "keen::GameKnowledgeQueryResourceDb";
constexpr char kFeature[] = "quests.local_npc_dialogue";

nd::Store& store() {
    static nd::Store s;
    return s;
}

nd::MapLayout g_map_layout{};
std::atomic<bool> g_symbols_ok{false};
std::atomic<bool> g_fault_logged{false};
std::atomic<bool> g_poll_session{false};

std::mutex g_index_mu;
std::shared_ptr<const nd::DialogueDataIndex> g_index;
const void* g_index_journal_ptr = nullptr;
size_t g_index_journal_len = 0;
std::atomic<uint64_t> g_index_epoch{0};

bool read_const(const char* name, int64_t* out) { return g_api->constant && g_api->constant(kstr(name), out) == KILN_OK; }

void report_fault(const char* what, int status) {
    if (g_fault_logged.exchange(true)) return;
    KW("client NPC dialogue read faulted (%s, status %d): off until the game restarts", what, status);
    static const KilnCapsApi* c = static_cast<const KilnCapsApi*>(g_api->service(kstr(KILN_CAPS_SERVICE), 1));
    static const char kWhy[] = "kiln.knowledge: reading the client's NPC dialogue records faulted; off until restart";
    if (c && c->report)
        c->report(g_owner, kstr(kFeature), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, KilnStr{kWhy, sizeof kWhy - 1});
}

// Reflects GameKnowledgeQueryResource(.actions) -> element struct -> { type (enum Knowledge/Query/Dialog), query }
// by name from kiln.types, with zero compiled-in offsets or enum numbers.
nd::QueryActionLayout reflect_query_actions(const KilnTypesApi* T, const qb::Layout& L) {
    nd::QueryActionLayout out{};
    if (!T || !T->type_by_name || !T->type_info || !T->type_field || !T->type_enum) return out;
    auto unwrap = [&](const KilnType* ty) -> const KilnType* {
        for (int i = 0; ty && i < 8; ++i) {
            KilnTypeInfo ti{};
            ti.size = sizeof ti;
            if (T->type_info(ty, &ti) != KILN_OK || ti.kind != KILN_TYPE_TYPEDEF || !ti.inner) return ty;
            ty = ti.inner;
        }
        return ty;
    };
    const KilnType* action_elem = nullptr;
    for (const char* owner_name : {"keen::GameKnowledgeQueryResource", "keen::GameKnowledgeQueryResourceBase"}) {
        const KilnType* owner = unwrap(T->type_by_name(kstr(owner_name)));
        if (!owner) continue;
        KilnTypeInfo bi{};
        bi.size = sizeof bi;
        if (T->type_info(owner, &bi) != KILN_OK) continue;
        for (uint32_t i = 0; i < bi.field_count; ++i) {
            KilnTypeField f{};
            if (T->type_field(owner, i, &f) != KILN_OK || !f.name.ptr) continue;
            if (std::string_view(f.name.ptr, f.name.len) == "actions") {
                out.actions_off = static_cast<uint32_t>(f.offset);
                KilnTypeInfo ai{};
                ai.size = sizeof ai;
                const KilnType* ft = unwrap(f.type);
                if (ft && T->type_info(ft, &ai) == KILN_OK) action_elem = unwrap(ai.inner);
                break;
            }
        }
        if (action_elem) break;
    }
    if (!action_elem) return out;
    KilnTypeInfo ei{};
    ei.size = sizeof ei;
    if (T->type_info(action_elem, &ei) != KILN_OK || !ei.type_size) return out;
    out.action_size = ei.type_size;
    const KilnType* kind_enum = nullptr;
    bool got_type = false, got_query = false;
    for (uint32_t i = 0; i < ei.field_count; ++i) {
        KilnTypeField f{};
        if (T->type_field(action_elem, i, &f) != KILN_OK || !f.name.ptr) continue;
        const std::string_view n(f.name.ptr, f.name.len);
        if (n == "type") {
            out.action_type = static_cast<uint32_t>(f.offset);
            kind_enum = unwrap(f.type);
            got_type = true;
        } else if (n == "query") {
            out.action_query = static_cast<uint32_t>(f.offset);
            got_query = true;
        }
    }
    if (!got_type || !got_query || !kind_enum) return out;
    KilnTypeInfo ki{};
    ki.size = sizeof ki;
    if (T->type_info(kind_enum, &ki) != KILN_OK) return out;
    for (uint32_t i = 0; i < ki.field_count; ++i) {
        KilnStr ename{};
        int64_t val = -1;
        if (T->type_enum(kind_enum, i, &ename, &val) != KILN_OK || !ename.ptr || val < 0 || val > 255) continue;
        const std::string_view sv(ename.ptr, ename.len);
        if (sv == "Knowledge" || sv == "knowledge") {
            out.kind_knowledge = static_cast<uint8_t>(val);
            out.has_kind_knowledge = true;
        } else if (sv == "Query" || sv == "query") {
            out.kind_query = static_cast<uint8_t>(val);
            out.has_kind_query = true;
        } else if (sv == "Dialog" || sv == "dialog") {
            out.kind_dialog = static_cast<uint8_t>(val);
            out.has_kind_dialog = true;
        }
    }
    (void)L;
    return out;
}

bool pick_game_resource(const KilnAssetsApi* A, uint32_t type, KilnAssetKey* out) {
    if (!A || !A->resource_list || !A->resource_data) return false;
    size_t count = 0;
    A->resource_list(type, nullptr, 0, &count);
    if (!count) return false;
    std::vector<KilnAssetKey> keys(count);
    if (A->resource_list(type, keys.data(), keys.size(), &count) != KILN_OK) return false;
    keys.resize(std::min(count, keys.size()));
    const bool knows_new = A->header.size >= sizeof(KilnAssetsApi) && A->resource_is_new != nullptr;
    size_t games = 0;
    const int at =
        qb::game_resource(keys.size(), [&](size_t i) { return knows_new && A->resource_is_new(&keys[i]) == 1; }, &games);
    if (at < 0) return false;
    *out = keys[static_cast<size_t>(at)];
    return true;
}

// Lazily builds the static journal + query db + NpcDialog template index via kiln.assets (includes mods' native quests
// and dialogues served through kiln.assets). Verified once per world epoch so steady-state client ticks make zero
// kiln.assets lookups or allocations; rebuilds automatically if the journal resource bytes moved across worlds.
std::shared_ptr<const nd::DialogueDataIndex> ensure_data_index(void*) {
    const uint64_t cur_epoch = store().world_epoch();
    if (g_index_epoch.load(std::memory_order_acquire) == cur_epoch) {
        std::lock_guard lk(g_index_mu);
        if (g_index) return g_index;
    }

    if (!qb::layout_set()) ensure_layout();
    const qb::Layout& L = qb::layout();
    if (!L.has(qb::kPartJournal | qb::kPartTemplates | qb::kPartLines) || !L.blob_count) return nullptr;

    const auto* A = static_cast<const KilnAssetsApi*>(g_api->service(kstr(KILN_ASSETS_SERVICE), 1));
    if (!A || A->header.size < offsetof(KilnAssetsApi, resource_data) + sizeof(A->resource_data) || !A->resource_list ||
        !A->resource_data)
        return nullptr;

    KilnAssetKey jkey{};
    if (!pick_game_resource(A, qb::kTypeJournal, &jkey)) return nullptr;
    const void* jptr = nullptr;
    size_t jlen = 0;
    if (A->resource_data(&jkey, &jptr, &jlen) != KILN_OK || !jptr || !jlen) return nullptr;

    {
        std::lock_guard lk(g_index_mu);
        if (g_index && g_index_journal_ptr == jptr && g_index_journal_len == jlen) {
            g_index_epoch.store(cur_epoch, std::memory_order_release);
            return g_index;
        }
    }

    auto idx = std::make_shared<nd::DialogueDataIndex>();

    // Optional: GameKnowledgeQueryResourceDb for named (Extern) query expansion.
    const KilnTypesApi* T = kiln::game_enum::types(g_api);
    const nd::QueryActionLayout alay = reflect_query_actions(T, L);
    KilnAssetKey qkey{};
    const uint32_t qtype = qb::fnv1a(kQueryDbTypeName, sizeof(kQueryDbTypeName) - 1);
    if (pick_game_resource(A, qtype, &qkey)) {
        const void* qptr = nullptr;
        size_t qlen = 0;
        if (A->resource_data(&qkey, &qptr, &qlen) == KILN_OK && qptr && qlen)
            idx->add_query_db(L, alay, static_cast<const uint8_t*>(qptr), qlen);
    }

    if (!idx->add_journal(L, static_cast<const uint8_t*>(jptr), jlen)) return nullptr;

    // Walk every TemplateResource in kiln.assets (both game and mod templates) and index those carrying NpcDialog.
    size_t tcount = 0;
    A->resource_list(qb::kTypeTemplate, nullptr, 0, &tcount);
    if (tcount > 0 && tcount < 262144) {
        std::vector<KilnAssetKey> tkeys(tcount);
        if (A->resource_list(qb::kTypeTemplate, tkeys.data(), tkeys.size(), &tcount) == KILN_OK) {
            tkeys.resize(std::min(tcount, tkeys.size()));
            for (const KilnAssetKey& tk : tkeys) {
                if (tk.part != 0) continue;
                const void* tptr = nullptr;
                size_t tlen = 0;
                if (A->resource_data(&tk, &tptr, &tlen) == KILN_OK && tptr && tlen >= L.tpl_size)
                    idx->add_template(L, static_cast<const uint8_t*>(tptr), tlen);
            }
        }
    }
    idx->finish();

    std::lock_guard lk(g_index_mu);
    g_index = idx;
    g_index_journal_ptr = jptr;
    g_index_journal_len = jlen;
    g_index_epoch.store(cur_epoch, std::memory_order_release);
    KI("client NPC dialogue data index built (%zu options indexed)", idx->option_count());
    return g_index;
}

uint32_t read_local_player() noexcept {
    static const KilnClientApi* c = static_cast<const KilnClientApi*>(g_api->service(kstr(KILN_CLIENT_SERVICE), 1));
    if (!c || !c->state) return 0;
    KilnClientState st{};
    st.size = sizeof st;
    if (c->state(&st) != KILN_OK) return 0;
    return st.local_player;
}

nd::Frame poll_session() noexcept {
    KilnSessionInfo s{};
    s.size = sizeof s;
    try {
        if (g_api->session(&s) != KILN_OK || s.state == KILN_SESSION_NONE || !s.sessions[KILN_WORLD_CLIENT]) return {};
    } catch (...) {
        return {};
    }
    nd::Frame f;
    f.world = s.worlds[KILN_WORLD_CLIENT];
    f.session = s.sessions[KILN_WORLD_CLIENT];
    f.local_player = read_local_player();
    return f;
}

nd::Frame sample_frame(void*) {
    nd::Frame f;
    if (!store().client_session(f.session)) return f;
    if (!g_symbols_ok.load(std::memory_order_acquire)) {
        f.why_off = KILN_NPC_DLG_WHY_NO_SYMBOLS;
        return f;
    }
    if (qb::layout_set() && !qb::layout().query_ok()) {
        f.why_off = KILN_NPC_DLG_WHY_NO_LAYOUT;
        return f;
    }
    if (g_poll_session.load(std::memory_order_acquire)) {
        const auto now = poll_session();
        if (f.session && f.session != now.session) return f;
        f = now;
    } else {
        f.world = g_api->world(KILN_WORLD_CLIENT);
        f.local_player = read_local_player();
    }
    if (!f.world || !g_api->singleton) return f;
    f.ui_play = g_api->singleton(f.world, kstr(kUiPlayName));
    f.knowledge = qb::layout_set() ? g_api->singleton(f.world, kstr(kKnowledgeName)) : 0;
    if (f.knowledge) {
        const auto v = gf::quests::localKnowledgeVersion::call(g_owner, reinterpret_cast<void*>(f.knowledge));
        f.version_ok = v.ok();
        f.version = v.ok() ? v.value : 0;
        if (!v.ok()) {
            report_fault("knowledge version getter", static_cast<int>(v.status));
            f.why_off = KILN_NPC_DLG_WHY_FAULTED;
        }
    }
    return f;
}

struct MapHeader {
    uint32_t count = 0;
    uint64_t cap = 0;
    uintptr_t bits = 0;
    uintptr_t keys = 0;
    uintptr_t values = 0;
    bool operator==(const MapHeader&) const = default;
};

bool read_map_header(uintptr_t map, const nd::MapLayout& L, MapHeader& h) {
    h = {};
    if (!rd(map + L.map_count, &h.count) || !rd(map + L.map_cap, &h.cap)) return false;
    if (h.count == 0 || h.cap == 0) return true;
    return rd(map + L.map_bits, &h.bits) && rd(map + L.map_keys, &h.keys) && rd(map + L.map_values, &h.values);
}

bool header_sane(const MapHeader& h) {
    if (h.cap == 0) return h.count == 0;
    if (h.cap > nd::kMaxMapCap || (h.cap & (h.cap - 1u)) != 0 || h.count > h.cap) return false;
    return h.count == 0 || (h.bits && h.keys && h.values);
}

// Reads occupied slots of G38UiPlayData + play_map under SEH (through rd / copy_guarded). Bounded by kMaxLoadedNpcs
// and kMaxOptionsPerNpc; re-checks the map header after scanning so a concurrent mutation/rehash returns Retry rather
// than publishing torn data or latching a permanent fault. Only real faults or impossible layouts return Fault.
nd::ReadMapStatus read_dialog_map(uintptr_t ui_play, std::vector<nd::RawNpcRecord>& out, void*) {
    out.clear();
    const nd::MapLayout& L = g_map_layout;
    const uintptr_t map = ui_play + static_cast<uintptr_t>(L.play_map);

    MapHeader h1{};
    if (!read_map_header(map, L, h1)) {
        report_fault("dialog map header", 0);
        return nd::ReadMapStatus::Fault;
    }
    auto fault_or_retry = [&](const char* what) -> nd::ReadMapStatus {
        MapHeader h2{};
        if (read_map_header(map, L, h2) && h2 != h1) return nd::ReadMapStatus::Retry;
        report_fault(what, 0);
        return nd::ReadMapStatus::Fault;
    };
    if (!header_sane(h1)) return fault_or_retry("dialog map bounds");
    if (h1.count == 0 || h1.cap == 0) return nd::ReadMapStatus::Ok;

    // Post-thread-only reusable bitmap buffer (read_dialog_map runs strictly inside Store::stepping_ guard).
    static std::vector<uint64_t> bits;
    const uint64_t words = (h1.cap + 63u) / 64u;
    bits.resize(static_cast<size_t>(words));
    if (!copy_guarded(bits.data(), reinterpret_cast<const void*>(h1.bits), bits.size() * sizeof(uint64_t)))
        return fault_or_retry("dialog map bitmap");

    out.reserve(std::min<uint32_t>(h1.count, nd::kMaxLoadedNpcs));
    uint32_t seen = 0;
    for (uint64_t w = 0; w < words && seen < h1.count && seen < nd::kMaxLoadedNpcs; ++w) {
        uint64_t mask = bits[static_cast<size_t>(w)];
        while (mask && seen < h1.count && seen < nd::kMaxLoadedNpcs) {
            const uint32_t bit = static_cast<uint32_t>(std::countr_zero(mask));
            mask &= mask - 1u;
            const uint64_t slot = w * 64u + bit;
            if (slot >= h1.cap) break;

            uint32_t entity_id = 0;
            if (!rd(h1.keys + static_cast<uintptr_t>(slot * sizeof(uint32_t)), &entity_id))
                return fault_or_retry("dialog map key");
            if (!entity_id) continue;

            const uintptr_t rec = h1.values + static_cast<uintptr_t>(slot * static_cast<uint64_t>(L.rec_size));
            uint32_t status = 0;
            uint8_t is_flame = 0, max_hint = 0;
            if (!rd(rec + L.rec_status, &status) || !rd(rec + L.rec_is_flame, &is_flame) ||
                !rd(rec + L.rec_max_hint, &max_hint))
                return fault_or_retry("dialog record fields");
            // kiln-game-value: not a game value: sanity guard against struct drift on a new build (status is 0..2, hint 0..3)
            if (status > 16 || (status == nd::kRecordReadyStatus && (is_flame > 1 || max_hint > 16)))
                return fault_or_retry("dialog record layout");

            nd::RawNpcRecord row;
            row.entity_id = entity_id;
            row.status = status;
            row.is_flame = is_flame;
            row.max_hint = max_hint;

            if (status == nd::kRecordReadyStatus) {
                uintptr_t opt_list = 0;
                uint64_t opt_count = 0;
                if (!rd(rec + L.rec_options_list, &opt_list) || !rd(rec + L.rec_options_count, &opt_count))
                    return fault_or_retry("dialog record options header");
                if (opt_count > 4096 || (opt_count > 0 && !opt_list))
                    return fault_or_retry("dialog record options bounds");
                const uint64_t take = std::min<uint64_t>(opt_count, nd::kMaxOptionsPerNpc);
                if (take > 0) {
                    row.options.reserve(static_cast<size_t>(take));
                    for (uint64_t i = 0; i < take; ++i) {
                        const uintptr_t entry = opt_list + static_cast<uintptr_t>(i * static_cast<uint64_t>(L.entry_size));
                        uint32_t opt_id = 0;
                        uint8_t opt_hint = 0;
                        if (!rd(entry + L.entry_line, &opt_id) || !rd(entry + L.entry_hint, &opt_hint))
                            return fault_or_retry("dialog option entry");
                        if (opt_hint > 16) return fault_or_retry("dialog option layout");
                        if (opt_id) row.options.push_back(nd::RawOption{opt_id, opt_hint});
                    }
                }
            }
            out.push_back(std::move(row));
            ++seen;
        }
    }

    // Confirm the map header did not move or rehash while scanning slots.
    MapHeader h2{};
    if (!read_map_header(map, L, h2)) {
        report_fault("dialog map tail check", 0);
        return nd::ReadMapStatus::Fault;
    }
    if (h2 != h1) {
        out.clear();
        return nd::ReadMapStatus::Retry;
    }
    return nd::ReadMapStatus::Ok;
}

// Evaluates whether an option has been heard in BOTH Shared (mode 0) and Personal (mode 2) on the client's
// G38Knowledge copy, matching ui_dialog's check.
uint8_t eval_option_heard(uintptr_t knowledge, uint32_t option_id, void*) {
    alignas(8) uint8_t q12[64] = {};
    if (!qb::encode_query(qb::layout(), qb::query_bool(option_id), q12, sizeof q12)) return KILN_NPC_DLG_HEARD_UNKNOWN;

    auto ask = [&](uint32_t mode, bool* met) -> int {
        alignas(8) uint8_t out[16] = {};
        alignas(8) uint8_t opts[8] = {};
        std::memcpy(opts, &mode, 4);
        opts[4] = 1;
        const auto r = gf::quests::localQueryEval::call(g_owner, out, reinterpret_cast<void*>(knowledge), q12, opts);
        if (!r.ok()) {
            report_fault("local query evaluator (heard)", static_cast<int>(r.status));
            return -1;
        }
        if (out[0] == static_cast<uint8_t>(g_map_layout.eval_not_found)) {
            *met = false;
            return 1;
        }
        if (out[0] != 0) return 0;  // unknown error code
        *met = (out[8] & 0x04) != 0;
        return 1;
    };

    bool shared_met = false, personal_met = false;
    const int s = ask(KILN_KNOW_MODE_SHARED, &shared_met);
    if (s < 0) return nd::kEvalFault;
    if (s == 1 && !shared_met) return KILN_NPC_DLG_HEARD_NO;  // Shared && Personal is already false
    const int p = ask(KILN_KNOW_MODE_PERSONAL, &personal_met);
    if (p < 0) return nd::kEvalFault;
    if (p == 1 && !personal_met) return KILN_NPC_DLG_HEARD_NO;
    if (s == 1 && p == 1) return (shared_met && personal_met) ? KILN_NPC_DLG_HEARD_YES : KILN_NPC_DLG_HEARD_NO;
    return KILN_NPC_DLG_HEARD_UNKNOWN;
}

void KILN_CALL on_client_post(const KilnTickInfo*, void*) {
    store().post(&sample_frame, &read_dialog_map, &eval_option_heard, &ensure_data_index, nullptr);
}

void KILN_CALL on_world(const KilnWorldEvent* e, void*) {
    if (!e || e->size < offsetof(KilnWorldEvent, session) + sizeof(e->session) || e->kind != KILN_WORLD_CLIENT) return;
    if (e->event == KILN_WORLD_STARTED) store().world_started(e->session);
    else if (e->event == KILN_WORLD_STOPPING) store().world_stopped(e->session);
}

}  // namespace

KilnResult KILN_CALL local_npc_dialogue_summary(KilnNpcDialogueSummary* out, KilnEntity* out_npcs, uint32_t cap,
                                                uint32_t* out_count) {
    if (g_poll_session.load(std::memory_order_acquire)) store().refresh_session(&poll_session);
    return store().summary(out, out_npcs, cap, out_count);
}

KilnResult KILN_CALL local_npc_dialogue_read(KilnEntity npc, KilnNpcDialogueOption* options, uint32_t option_cap,
                                             uint32_t* quest_ids, uint32_t quest_cap, KilnNpcDialogueInfo* out) {
    if (g_poll_session.load(std::memory_order_acquire)) store().refresh_session(&poll_session);
    return store().read(npc, options, option_cap, quest_ids, quest_cap, out);
}

void local_npc_dialogue_main() {
    if (!g_api->side || g_api->side() != KILN_SIDE_CLIENT) {
        store().set_off(KILN_NPC_DLG_WHY_NOT_CLIENT);
        return;
    }
    const bool feat_ok = g_api->feature(kstr(kFeature)) && g_api->feature(kstr("singletons")) && g_api->singleton &&
                         gf::quests::localQueryEval::is_resolved() && gf::quests::localKnowledgeVersion::is_resolved();
    if (!feat_ok) {
        store().set_off(KILN_NPC_DLG_WHY_NO_SYMBOLS);
        KI("client NPC dialogue reads off: feature %s is off on this build", kFeature);
        return;
    }
    nd::MapLayout L{};
    const bool got = read_const("quests/play.dialog_map", &L.play_map) && read_const("quests/dmap.bits", &L.map_bits) &&
                     read_const("quests/dmap.cap", &L.map_cap) && read_const("quests/dmap.keys", &L.map_keys) &&
                     read_const("quests/dmap.values", &L.map_values) && read_const("quests/dmap.count", &L.map_count) &&
                     read_const("quests/drec.size", &L.rec_size) && read_const("quests/drec.status", &L.rec_status) &&
                     read_const("quests/drec.is_flame", &L.rec_is_flame) &&
                     read_const("quests/drec.options_list", &L.rec_options_list) &&
                     read_const("quests/drec.options_count", &L.rec_options_count) &&
                     read_const("quests/drec.max_hint", &L.rec_max_hint) &&
                     read_const("npcspeech/rec.entry_size", &L.entry_size) &&
                     read_const("npcdialog/entry.line", &L.entry_line) && read_const("npcdialog/entry.hint", &L.entry_hint) &&
                     read_const("quests/eval.not_found", &L.eval_not_found);
    if (!got || !L.sane()) {
        store().set_off(KILN_NPC_DLG_WHY_NO_LAYOUT);
        KW("client NPC dialogue reads off: dialog record map layout did not pass sanity checks");
        return;
    }
    g_map_layout = L;
    g_symbols_ok.store(true, std::memory_order_release);

    KilnHandle h = 0;
    bool ticking = false;
    try {
        ticking = g_api->subscribe_world_tick &&
                  g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_POST, &on_client_post, nullptr, &h) ==
                      KILN_OK;
    } catch (...) {}
    if (!ticking) {
        g_symbols_ok.store(false, std::memory_order_release);
        store().set_off(KILN_NPC_DLG_WHY_NO_SYMBOLS);
        KW("client NPC dialogue reads off: no client world step");
        return;
    }
    const bool can_poll = g_api->size >= offsetof(KilnApi, session) + sizeof(g_api->session) && g_api->session;
    g_poll_session.store(can_poll, std::memory_order_release);
    KilnHandle w = 0;
    try {
        if (g_api->subscribe_world) g_api->subscribe_world(g_owner, &on_world, nullptr, &w);
    } catch (...) {}
    KI("client NPC dialogue reads on (%s)", kFeature);
}

}  // namespace kiln::knowledge
