// SPDX-License-Identifier: MIT
// Host test of the Gate's per-frame binder (gate_frame.h, lane G10) over the real Gate core (core/src/services/
// gate_core.cpp), the real actions store and a fake kiln.world (entities with a CurrentTransform, a tracked-write queue
// that runs in "the step" after "the game's programs", teleport): frame leases with the soft budget (Q4) and the strict
// one, a frame write applied once per step with its owner (PENDING, then APPLIED with before/after), two mods in one
// turn (load order, sameTurn), holds at the after-programs point against the game's own changes, revert on removal,
// stale keys, unproven position fields, the old write paths noted under their owner, the teleport action with its receipt,
// and the program slots' read. Run by test-gate-frame.sh (ASan/UBSan).
#include "transform_fixture.h"
#include <algorithm>
#include <nlohmann/json.hpp>

#include "gate_frame_fakes.h"

using namespace gfx;

namespace {

uint64_t put_extra(Fixture& f, KilnOwner owner, uint32_t entity, int64_t value) {
    auto w = wr(f.b->field(FakeExtraField::kField), Creatures::key(entity), vi(value));
    w.source = ks("synthetic source");
    uint64_t ticket = 0;
    f.g->write(owner, &w, &ticket);
    return ticket;
}

void test_extra_frame_field_dispatch() {
    FakeExtraField extra;
    Fixture f({}, &extra);
    const auto owner = f.mod("integer");
    const auto key = Creatures::key(11);
    const int64_t exact = (1ll << 60) + 123;
    extra.values[11] = exact;
    KilnContentValue read{};
    check(f.g->read(owner, f.b->field(FakeExtraField::kField), &key, &read) == KILN_OK &&
          read.type == KILN_CV_INT && read.i == exact && f.world.transform_reads == 0,
          "test_extra_frame_field_dispatch: typed integer read never accesses transform");
    f.world.writable = false;  // transform mapping is independent of the extra backend
    const auto ticket = put_extra(f, owner, 11, exact + 2);
    f.tick();
    check(res(*f.g, ticket).outcome == KILN_GATE_PENDING && extra.values[11] == exact + 2 &&
          extra.prepared == 1 && extra.destroyed == 0 && f.world.writable_checks == 0,
          "test_extra_frame_field_dispatch: prepare and submit without transform writable or numeric conversion");
    f.tick();
    const auto result = res(*f.g, ticket);
    check(result.outcome == KILN_GATE_APPLIED && result.before.type == KILN_CV_INT && result.before.i == exact &&
          result.after.type == KILN_CV_INT && result.after.i == exact + 2 && extra.destroyed == 1,
          "test_extra_frame_field_dispatch: actual typed completion reaches the core and destroys work once");
    const auto before_reads = extra.reads;
    const auto stale = Creatures::key(11, 2);
    check(f.b->desc().read(f.b->desc().user, &stale, FakeExtraField::kField, &read) == KILN_ERR_NOT_FOUND &&
          extra.reads == before_reads, "test_extra_frame_field_dispatch: stale key refused before extra read");
    extra.immediate = true;
    const auto now = put_extra(f, owner, 11, exact + 4);
    f.tick();
    check(res(*f.g, now).outcome == KILN_GATE_APPLIED && extra.values[11] == exact + 4 &&
          extra.prepared == 2 && extra.destroyed == 2 && f.world.queued.empty(),
          "test_extra_frame_field_dispatch: immediate typed write with a ticket finishes synchronously");
    extra.immediate = false;
    extra.refuse_prepare = true;
    const auto refused = put_extra(f, owner, 11, exact + 6);
    f.tick();
    check(res(*f.g, refused).outcome == KILN_GATE_REFUSED && extra.prepared == extra.destroyed,
          "test_extra_frame_field_dispatch: prepare refusal allocates and queues nothing");
    extra.refuse_prepare = false;
    extra.submit_result = KILN_ERR_UNAVAILABLE;
    const auto not_submitted = put_extra(f, owner, 11, exact + 6);
    f.tick();
    check(res(*f.g, not_submitted).outcome == KILN_GATE_REFUSED && extra.prepared == extra.destroyed,
          "test_extra_frame_field_dispatch: submit refusal destroys prepared work");
    extra.submit_result = KILN_OK;
    extra.submit_inline = true;
    const auto inline_ticket = put_extra(f, owner, 11, exact + 8);
    f.tick();
    const auto inline_result = res(*f.g, inline_ticket);
    check(inline_result.outcome == KILN_GATE_APPLIED && inline_result.after.i == exact + 8 &&
          f.b->inflight() == 0 && extra.prepared == extra.destroyed,
          "test_extra_frame_field_dispatch: inline typed completion keeps share and work lifetime correct");
    extra.submit_inline = false;
    const auto& desc = f.b->desc();
    check(desc.owned_effect != nullptr && desc.journal_json != nullptr,
          "test_extra_frame_field_dispatch: owned and journal callbacks route to extra ops");
    if (desc.owned_effect) {
        KilnGateBindWrite w{};
        w.bind = KILN_GATE_BIND_HOLD, w.field = FakeExtraField::kField, w.source = ks("causal source");
        w.value = vi(exact + 6);
        KilnGateEffectHold hold{};
        hold.mod = ks("claim owner");
        KilnGateBindEffect e{};
        e.size = sizeof e, e.event = KILN_GATE_EFFECT_KEY_GONE, e.flags = KILN_GATE_EFFECT_F_NO_MEMORY;
        e.session = 77, e.mod = ks("causal mod"), e.holds = &hold, e.hold_count = 1;
        KilnGateResult out{};
        out.size = sizeof out, out.outcome = KILN_GATE_APPLIED;
        const auto prepared = extra.prepared;
        desc.owned_effect(desc.user, &stale, &w, &e, &out);
        check(out.outcome == KILN_GATE_APPLIED && extra.prepared == prepared && !extra.seen.empty() &&
              extra.seen.back().event == KILN_GATE_EFFECT_KEY_GONE && extra.seen.back().session == 77 &&
              extra.seen.back().mod == "causal mod" && extra.seen.back().source == "causal source" &&
              extra.seen.back().mods == std::vector<std::string>{"claim owner"},
              "test_extra_frame_field_dispatch: metadata-only owned work passes full borrowed effect without touching a stale key");
    } else check(false, "test_extra_frame_field_dispatch: metadata-only owned work passes full borrowed effect without touching a stale key");
    char json[80] = {};
    size_t length = 0;
    check(desc.journal_json && desc.journal_json(desc.user, &key, FakeExtraField::kField, json, sizeof json, &length) == KILN_OK &&
          std::string(json) == R"({"synthetic":true})", "test_extra_frame_field_dispatch: backend journal evidence is forwarded");
    check(desc.field_count == GF::kFieldCount && GF::kTeleport == 8 && !GF::is_value_field(FakeExtraField::kField),
          "test_extra_frame_field_dispatch: production descriptors and transform codec remain unchanged");
}

void test_extra_frame_field_shared_backlog() {
    FakeExtraField extra;
    Fixture f({}, &extra);
    f.world.max_open = 4096;
    f.world.per_step = 512;
    const auto owner = f.mod("mixed");
    std::vector<uint64_t> tickets;
    for (uint32_t entity = 1000; entity < 1600; ++entity) {
        f.world.spawn(entity);
        extra.values[entity] = 1;
        tickets.push_back(entity % 2 ? put_extra(f, owner, entity, 17) : f.put(owner, GF::kScaleX, entity, 2));
    }
    f.tick();
    check(f.b->inflight() == 512 && f.b->waiting() == 88 && f.world.submitted_entities.size() == 512 && extra.prepared == 300,
          "test_extra_frame_field_shared_backlog: mixed fields share one 512 inflight allowance and one backlog");
    f.tick();
    bool fifo = f.world.submitted_entities.size() == 600;
    for (size_t i = 0; i < f.world.submitted_entities.size(); ++i) fifo &= f.world.submitted_entities[i] == 1000 + i;
    check(fifo && f.b->inflight() == 88 && f.b->waiting() == 0,
          "test_extra_frame_field_shared_backlog: mixed field submission preserves shared FIFO");
    f.tick();
    bool all = true;
    for (auto t : tickets) all &= res(*f.g, t).outcome == KILN_GATE_APPLIED;
    check(all && f.b->inflight() == 0 && extra.prepared == extra.destroyed,
          "test_extra_frame_field_shared_backlog: both field kinds complete and release the same share");
    // A second burst leaves both queued and backlogged owned work when an any-thread world invalidation arrives.
    for (uint32_t entity = 1000; entity < 1600; ++entity)
        if (entity % 2) put_extra(f, owner, entity, 19); else f.put(owner, GF::kScaleX, entity, 3);
    ++f.steps;
    f.g->turn(KILN_WORLD_SERVER, f.steps);
    const auto applied = extra.applied, destroyed = extra.destroyed;
    bool metadata_done = false;
    std::thread invalidate([&] {
        f.b->world_changing();
        const auto& desc = f.b->desc();
        if (!desc.owned_effect) return;
        KilnGateBindWrite w{};
        w.bind = KILN_GATE_BIND_HOLD, w.field = FakeExtraField::kField, w.source = ks("stop");
        KilnGateBindEffect e{};
        e.size = sizeof e, e.event = KILN_GATE_EFFECT_WORLD_END, e.flags = KILN_GATE_EFFECT_F_NO_MEMORY;
        e.mod = ks("stopping");
        const auto key = Creatures::key(11);
        KilnGateResult out{};
        out.size = sizeof out, out.outcome = KILN_GATE_APPLIED;
        desc.owned_effect(desc.user, &key, &w, &e, &out);
        metadata_done = out.outcome == KILN_GATE_APPLIED;
    });
    invalidate.join();
    check(extra.invalidations == 1 && extra.applied == applied && extra.destroyed == destroyed,
          "test_extra_frame_field_shared_backlog: any-thread and NO_MEMORY invalidation leave work deferred");
    check(metadata_done && f.b->waiting() == 88,
          "test_extra_frame_field_shared_backlog: metadata-only invalidation cannot drain the world-thread backlog");
    f.b->pre(++f.steps);
    check(f.b->waiting() == 0 && extra.destroyed > destroyed,
          "test_extra_frame_field_shared_backlog: stale backlog destroyed on the world thread");
    f.world.stop();
    check(f.b->inflight() == 0 && extra.prepared == extra.destroyed && extra.applied == applied,
          "test_extra_frame_field_shared_backlog: stale inflight and backlog work destroyed exactly once without application");
}

void target_entities(Fixture& f) { for (uint32_t e : {100u, 200u, 300u, UINT32_MAX}) f.world.spawn(e); }
void ticks(Fixture& f, int n = 6) { for (int i = 0; i < n; ++i) f.tick(); }

void test_ai_target_same_cell_backlog_order() {
    Fixture f;
    target_entities(f);
    f.world.max_open = 1;
    f.put(f.mod("filler"), GF::kScaleX, 12, 3);
    f.g->turn(KILN_WORLD_SERVER, ++f.steps);  // fill the tracked queue without running its update
    const auto& desc = f.b->desc();
    auto apply = [&](uint32_t entity, int64_t value) {
        const auto key = Creatures::key(entity, f.world.ents.at(entity).gen);
        KilnGateBindWrite w{};
        w.bind = KILN_GATE_BIND_ONCE, w.field = GF::kAiTarget, w.step = f.steps;
        w.value = vi(value), w.source = ks("backlog order");
        KilnGateBindEffect e{};
        e.size = sizeof e, e.event = KILN_GATE_EFFECT_APPLY, e.flags = KILN_GATE_EFFECT_F_WRITE_SCALAR;
        e.session = f.world.session, e.mod = ks("backlogged target"), e.expected = vi(0);
        KilnGateResult out{};
        out.size = sizeof out, out.outcome = KILN_GATE_APPLIED;
        desc.owned_effect(desc.user, &key, &w, &e, &out);
        return out;
    };
    apply(11, 100);
    check(f.b->waiting() == 1 && f.world.target(11) == 0,
          "test_ai_target_same_cell_backlog_order: older pair waits behind the full tracked queue");
    f.world.in_writes = true;
    const auto newer = apply(11, 200);
    check(newer.outcome == KILN_GATE_APPLIED && f.b->waiting() == 2 && f.world.target(11) == 0 &&
          f.world.target_now_writes == 0,
          "test_ai_target_same_cell_backlog_order: a newer revision cannot run synchronously ahead of its backlogged cell");
    apply(12, 300);
    check(f.world.target(12) == 300 && f.world.target_now_writes == 1,
          "test_ai_target_same_cell_backlog_order: unrelated cells retain synchronous pair writes");
    f.world.in_writes = false;
    f.world.step();
    f.world.pre();
    f.b->pre(++f.steps);
    f.world.step();
    check(f.world.target(11) == 100 && f.b->waiting() == 1,
          "test_ai_target_same_cell_backlog_order: the older pair physically applies first");
    f.world.pre();
    f.b->pre(++f.steps);
    f.world.step();
    check(f.world.target(11) == 200 && f.b->waiting() == 0,
          "test_ai_target_same_cell_backlog_order: the newer pair physically applies second");
    f.world.pre();
    check(f.b->inflight() == 0,
          "test_ai_target_same_cell_backlog_order: ordered receipts release all tracked work");
}

void test_ai_target_field_contract() {
    Fixture f; target_entities(f); const auto m = f.mod("target-contract");
    KilnGateField field{}; field.size = sizeof field; KilnGateKey key{};
    const auto resolved = f.g->resolve(ks("frame[e:11.1].ai.target"), &field, &key);
    check(resolved == KILN_OK && field.id == f.b->field(GF::kAiTarget) && key.a == 11 && key.b == 1 &&
          field.type == KILN_REGISTRY_TYPE_INT && field.space == KILN_GATE_SPACE_FRAME,
          "test_ai_target_field_contract: exact frame ref resolves to an integer entity field");
    check(field.holds == (1u << KILN_GATE_PIN) && field.cadence == KILN_GATE_CADENCE_STEP &&
          field.side == KILN_SIDE_SERVER && field.world_kind == KILN_WORLD_SERVER &&
          (field.flags & KILN_GATE_F_HOLD_STEP_LIMIT) && !(field.flags & (KILN_GATE_F_SAVED | KILN_GATE_F_CLIENT_OWNED |
             KILN_GATE_FIELD_SET_ONLY | KILN_GATE_FIELD_OWNED_EFFECTS)),
          "test_ai_target_field_contract: PIN/STEP/server metadata and public flags are exact");
    const auto& d = f.b->desc();
    const bool present = d.field_count == 10 && GF::kAiTarget == 9 && GF::kTeleport == 8;
    check(present && d.fields[GF::kAiTarget].min == 0 && d.fields[GF::kAiTarget].max == 4294967295.0 &&
          d.fields[GF::kAiTarget].save == KILN_GATE_SAVE_SESSION &&
          d.fields[GF::kAiTarget].flags == (KILN_GATE_FIELD_SET_ONLY | KILN_GATE_FIELD_OWNED_EFFECTS | KILN_GATE_F_HOLD_STEP_LIMIT) &&
          d.hold_point == KILN_GATE_POINT_AFTER_PROGRAMS && (d.flags & KILN_GATE_KIND_NO_SAVE),
          "test_ai_target_field_contract: descriptor has exact bounds, private flags, session policy and hold point");
    const auto reads = f.world.target_reads, life = f.world.target_life_reads, marks = f.world.target_marks;
    for (uint32_t op : {KILN_GATE_OP_ADD, KILN_GATE_OP_MUL}) {
        const auto r = res(*f.g, f.put_target(m, 11, vi(2), 0, op));
        check(r.outcome == KILN_GATE_REFUSED && std::string(r.reason) == "gate:not_exact: ai.target takes SET only",
              "test_ai_target_field_contract: arithmetic is refused immediately with the exact reason");
        uint64_t txn = 0, committed = 0; f.g->txn_begin(m, &txn);
        const auto member = f.put_target(m, 11, vi(2), 0, op, 0, txn);
        check(res(*f.g, member).outcome == KILN_GATE_REFUSED, "test_ai_target_field_contract: arithmetic cannot stage in a transaction");
        f.g->txn_commit(m, txn, &committed);
    }
    for (auto value : {vi(-1), vi(4294967296ll)}) {
        const auto r = res(*f.g, f.put_target(m, 11, value));
        check(r.outcome == KILN_GATE_REFUSED && std::string(r.reason) == "gate:range: ai.target takes 0..4294967295",
              "test_ai_target_field_contract: integer bounds are enforced before application");
    }
    for (auto value : {vf(1.5), KilnContentValue{}}) {
        const auto r = res(*f.g, f.put_target(m, 11, value));
        check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:not_exact"),
              "test_ai_target_field_contract: fractions and CV_NONE are not entity identities");
    }
    for (uint32_t kind : {KILN_GATE_MIN, KILN_GATE_MAX, KILN_GATE_RANGE}) {
        uint64_t ticket = 0; const auto handle = f.pin_target(m, 11, vi(200), &ticket, 0, kind);
        const auto r = res(*f.g, ticket);
        check(!handle && r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:no_hold: ai.target takes no"),
              "test_ai_target_field_contract: MIN/MAX/RANGE are refused before allocating a hold");
    }
    for (uint32_t cadence : {KILN_GATE_CADENCE_CHANGE, KILN_GATE_CADENCE_INLINE}) {
        uint64_t ticket = 0; const auto handle = f.pin_target(m, 11, vi(200), &ticket, 0, KILN_GATE_PIN, cadence);
        const auto r = res(*f.g, ticket);
        const std::string why = cadence == KILN_GATE_CADENCE_INLINE
            ? "gate:no_hold: ai.target cannot be held inside the game's step (cadence STEP, or its own)"
            : "gate:no_hold: ai.target has no such cadence (STEP, or its own)";
        check(!handle && r.outcome == KILN_GATE_REFUSED && std::string(r.reason) == why,
              "test_ai_target_field_contract: only STEP cadence is admitted");
    }
    check(f.world.target_reads == reads && f.world.target_life_reads == life && f.world.target_marks == marks,
          "test_ai_target_field_contract: refused requests do not enter the binder or touch components");
    const auto max = f.put_target(m, 11, vi(UINT32_MAX)); ticks(f, 2);
    const auto maximum = res(*f.g, max);
    check(maximum.outcome == KILN_GATE_APPLIED && maximum.after.type == KILN_CV_INT && maximum.after.i == UINT32_MAX &&
          f.world.target(11) == UINT32_MAX, "test_ai_target_field_contract: the full unsigned entity range stays integer-exact");
    const auto none = f.put_target(m, 11, vi(0)); ticks(f, 2);
    check(res(*f.g, none).outcome == KILN_GATE_APPLIED && f.world.target(11) == 0 && f.world.timer(11) == 0,
          "test_ai_target_field_contract: integer zero is None, not CV_NONE and not a preference pin");
    Fixture unavailable({}, nullptr, KILN_ERR_UNAVAILABLE);
    const auto owner = unavailable.mod("unavailable"); field = {}; field.size = sizeof field;
    unavailable.g->resolve(ks("frame[e:11].ai.target"), &field, nullptr);
    const auto reason = GF::AiTargetDeclaration::refusal(KILN_ERR_UNAVAILABLE);
    check(field.mapping == KILN_REGISTRY_UNMAPPED && std::string(field.reason) == reason &&
          std::string(res(*unavailable.g, unavailable.put_target(owner, 11, vi(0))).reason) == reason,
          "test_ai_target_field_contract: declaration failure is visible in resolve and immediate refusal");
    const auto transform = unavailable.put(owner, GF::kScaleX, 11, 1.5); ticks(unavailable, 2);
    check(res(*unavailable.g, transform).outcome == KILN_GATE_APPLIED && unavailable.world.get(11, GF::kScaleX) == 1.5,
          "test_ai_target_field_contract: declaration failure does not gate transform writes");
}

void test_ai_target_pending_once_and_game_change() {
    Fixture f; target_entities(f); const auto m = f.mod("target-once");
    f.world.game_select(11, 100); f.world.game_timer(11, 17);
    const auto ticket = f.put_target(m, 11, vi(200));
    check(res(*f.g, ticket).outcome == KILN_GATE_QUEUED && f.world.target(11) == 100,
          "test_ai_target_pending_once_and_game_change: once is queued without mutation at submission");
    ++f.steps; f.world.pre(); f.b->pre(f.steps); f.g->turn(KILN_WORLD_SERVER, f.steps);
    check(res(*f.g, ticket).outcome == KILN_GATE_PENDING && f.world.target(11) == 100 && f.world.target_pair_submitted == 1,
          "test_ai_target_pending_once_and_game_change: real core hands one owned pair to the binder");
    f.world.game_select(11, 300); f.world.step();
    check(f.world.target(11) == 200 && f.world.timer(11) == 17 && f.target_backend->record_count(Creatures::key(11, 0)) == 0,
          "test_ai_target_pending_once_and_game_change: pair applies after the game but is not promoted before receipt");
    f.tick(); const auto r = res(*f.g, ticket);
    check(r.outcome == KILN_GATE_APPLIED && r.before.type == KILN_CV_INT && r.before.i == 300 && r.after.type == KILN_CV_INT && r.after.i == 200,
          "test_ai_target_pending_once_and_game_change: actual integer receipt reaches the core");
    const auto j = journal(*f.g, "frame[e:11].ai.target");
    check(has(j, "\"before\":300,\"after\":200") && has(j, "\"effects\":") && has(j, "\"actualBefore\":300"),
          "test_ai_target_pending_once_and_game_change: ordinary and effect journals reconcile the actual receipt");
    f.core.revoke(m); ticks(f, 8);
    check(f.world.target(11) == 300 && f.world.timer(11) == 17,
          "test_ai_target_pending_once_and_game_change: once removal restores the actual pre-application selection");
    Fixture refused; target_entities(refused); const auto owner = refused.mod("mark-failure");
    refused.world.target_fail_mark = GT::kAggro;
    const auto failed = refused.put_target(owner, 11, vi(200)); ticks(refused, 2);
    check(res(*refused.g, failed).outcome == KILN_GATE_REFUSED && refused.world.target(11) == 0 && refused.world.timer(11) == 0 &&
          refused.target_backend->record_count(Creatures::key(11, 0)) == 0,
          "test_ai_target_pending_once_and_game_change: failed second mark never half-applies or promotes an effect");
}

void test_ai_target_equal_pin_and_timer_release() {
    Fixture f; target_entities(f); const auto a = f.mod("pin-a"), b = f.mod("pin-b");
    f.world.game_select(11, 200); f.world.game_timer(11, 17); const auto counter = f.world.target_counter(11);
    uint64_t ta = 0; const auto ha = f.pin_target(a, 11, vi(200), &ta); ticks(f, 3);
    check(ha && res(*f.g, ta).outcome == KILN_GATE_APPLIED && f.world.target(11) == 200 && f.world.timer(11) == INT64_MAX,
          "test_ai_target_equal_pin_and_timer_release: equal scalar still arms preference through the real lifecycle");
    ticks(f, 3);
    check(f.world.target_counter(11) == counter, "test_ai_target_equal_pin_and_timer_release: equal checks do not fabricate selection transitions");
    uint64_t tb = 0; const auto hb = f.pin_target(b, 11, vi(200), &tb); ticks(f, 6);
    const auto j = journal(*f.g, "frame[e:11].ai.target");
    check(hb && res(*f.g, tb).outcome == KILN_GATE_APPLIED && has(j, "pin-a") && has(j, "pin-b") && has(j, "\"effects\":"),
          "test_ai_target_equal_pin_and_timer_release: both equal-valued owners appear in ordinary and effect evidence");
    f.g->release(a, ha, KILN_GATE_REMOVAL_REVERT); ticks(f, 6);
    check(f.world.timer(11) == INT64_MAX && f.world.target(11) == 200,
          "test_ai_target_equal_pin_and_timer_release: ending one claim cannot disarm the other");
    f.g->release(b, hb, KILN_GATE_REMOVAL_REVERT); ticks(f, 8);
    check(f.world.target(11) == 200 && f.world.timer(11) == 0 && f.world.target_counter(11) == counter,
          "test_ai_target_equal_pin_and_timer_release: last timer-only release disarms without a scalar restore or counter rewind");
}

void test_ai_target_owner_removal_keep_drift_reload() {
    for (uint32_t removal : {KILN_GATE_REMOVAL_REVERT, KILN_GATE_REMOVAL_KEEP}) {
        Fixture f; target_entities(f); const auto m = f.mod("removed");
        f.world.game_timer(11, 17); f.pin_target(m, 11, vi(200), nullptr, removal); ticks(f, 3);
        f.world.ents[11].selected[0x200] = 0x77; f.world.ents[11].aggro[0xa10] = 0x66;
        const auto reads = f.world.target_reads, life = f.world.target_life_reads, marks = f.world.target_marks;
        std::thread revoke([&] { f.core.revoke(m); }); revoke.join();
        check(f.world.target_reads == reads && f.world.target_life_reads == life && f.world.target_marks == marks,
              "test_ai_target_owner_removal_keep_drift_reload: any-thread revoke does not touch game memory");
        ticks(f, 8);
        check(f.world.target(11) == (removal == KILN_GATE_REMOVAL_KEEP ? 200u : 0u) && f.world.timer(11) == 0 &&
              f.world.ents[11].selected[0x200] == 0x77 && f.world.ents[11].aggro[0xa10] == 0x66,
              "test_ai_target_owner_removal_keep_drift_reload: REVERT/KEEP selection policy and timer cleanup preserve unrelated spans");
        check(has(report(*f.g), removal == KILN_GATE_REMOVAL_KEEP ? "removed: kept" : "removed: reverted"),
              "test_ai_target_owner_removal_keep_drift_reload: completion retains the requested terminal meaning");
    }
    {
        Fixture f; target_entities(f); const auto m = f.mod("drift"); f.pin_target(m, 11, vi(200)); ticks(f, 3);
        f.core.revoke(m); f.tick(); f.world.game_timer(11, 44); ticks(f, 8);
        check(f.world.target(11) == 200 && f.world.timer(11) == 44 && has(report(*f.g), "drifted"),
              "test_ai_target_owner_removal_keep_drift_reload: dependency drift is kept, not reported reverted");
    }
    {
        Fixture f; target_entities(f); const auto old = f.mod("reload"); const auto before = f.world.target_counter(11);
        const auto h1 = f.pin_target(old, 11, vi(200)); ticks(f, 3);
        f.g->mod_reload(ks("reload"), KILN_GATE_RELOAD_BEGIN); f.core.revoke(old); ticks(f, 4);
        check(f.world.target(11) == 200 && f.world.timer(11) == INT64_MAX,
              "test_ai_target_owner_removal_keep_drift_reload: ordinary reload grace keeps the physical effect armed");
        const auto fresh = f.mod("reload"); const auto h2 = f.pin_target(fresh, 11, vi(200)); ticks(f, 6);
        f.g->mod_reload(ks("reload"), KILN_GATE_RELOAD_END); ticks(f, 3);
        const auto j = journal(*f.g, "frame[e:11].ai.target");
        check(h1 && h2 && h1 != h2 && f.world.timer(11) == INT64_MAX && f.world.target_counter(11) == static_cast<uint16_t>(before + 1) &&
              has(j, "\"claim\":" + std::to_string(h2)),
              "test_ai_target_owner_removal_keep_drift_reload: same-mod replacement transfers the claim without a transient disarm");
        f.g->release(fresh, h2, KILN_GATE_REMOVAL_REVERT); ticks(f, 8);
        check(f.world.target(11) == 0 && f.world.timer(11) == 0,
              "test_ai_target_owner_removal_keep_drift_reload: replacement owns the eventual cleanup");
    }
}

// ai.target step 4: Kiln's own writers (kiln.internal.world.aitarget) through the binder, with the real Gate core
GT::Backend::Sheltered sheltered_by(uint32_t entity, std::vector<std::pair<uint64_t, KilnOwner>> claims) {
    GT::Backend::Sheltered s;
    s.entity = entity;
    for (auto [hold, owner] : claims) {
        GT::Backend::ShelterClaim c;
        c.hold = hold, c.owner = owner;
        s.claims.push_back(c);
    }
    return s;
}
KilnResult forget_through(Fixture& f, KilnOwner service, uint32_t creature, std::vector<GT::Backend::Sheltered> list) {
    void* work = nullptr;
    std::string why;
    const KilnResult rc = f.target_backend->forget(service, creature, std::move(list), "Combat.Shelter", nullptr, nullptr, &work, &why);
    if (rc != KILN_OK || !work) return rc;
    return f.b->internal(GF::kAiTarget, KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, creature, 0}, work);
}
uint32_t slot_entity(Fixture& f, uint32_t e, int slot) {
    uint32_t id = 0;
    std::memcpy(&id, f.world.ents[e].aggro.data() + AT::slot_entity(*gfx::g_build, static_cast<size_t>(slot)), 4);
    return id;
}
void test_ai_target_internal_forget_noted_keep() {
    Fixture f; target_entities(f);
    const auto a = f.mod("shelter-a"), b = f.mod("shelter-b"), combat = f.core.make("service:kiln-combat");
    f.world.game_select(11, 200);
    f.world.game_timer(11, 17);
    const uint32_t player = 200;
    std::memcpy(f.world.ents[11].aggro.data() + AT::slot_entity(*gfx::g_build, 0), &player, 4);
    const auto counter = f.world.target_counter(11);
    check(forget_through(f, combat, 11, {sheltered_by(200, {{1, a}, {2, b}})}) == KILN_OK && f.world.target(11) == 200 &&
              slot_entity(f, 11, 0) == 200,
          "test_ai_target_internal_forget_noted_keep: the shelter's forget is queued, nothing is written at submission");
    ticks(f, 3);
    check(f.world.target(11) == 0 && slot_entity(f, 11, 0) == 0 && f.world.timer(11) == 0 &&
              f.world.target_counter(11) == static_cast<uint16_t>(counter + 1),
          "test_ai_target_internal_forget_noted_keep: it applies through the binder's tracked pair write");
    const auto j = journal(*f.g, "frame[e:11].ai.target");
    check(has(j, "shelter-a") && has(j, "shelter-b") && has(j, "\"removal\":\"keep\"") && !has(j, "\"removal\":\"revert\"") &&
              has(j, "\"via\":\"shelter\"") && has(j, "\"label\":\"Combat.Shelter\""),
          "test_ai_target_internal_forget_noted_keep: each claim owner's note is a ONCE row with removal KEEP beside the one "
          "recorded effect");
    f.world.game_select(11, 200);  // sheltering ended: the game picks the player again
    const auto marks = f.world.target_marks;
    f.core.revoke(a);
    ticks(f, 8);
    check(f.world.target(11) == 200 && f.world.target_marks == marks &&
              has(report(*f.g), R"({"mod":"shelter-a","ref":"frame[e:11].ai.target","outcome":"kept")"),
          "test_ai_target_internal_forget_noted_keep: an owner's removal keeps (no restore, no target none, no write)");
}

KilnResult prefer_through(Fixture& f, KilnOwner owner, uint32_t creature, uint32_t target, bool release = false) {
    void* work = nullptr;
    std::string why;
    const KilnResult rc = release ? f.target_backend->prefer_release(owner, creature, "CreatureRef.PreferTarget", &work)
                                  : f.target_backend->prefer(owner, creature, target, "CreatureRef.PreferTarget", &work, &why);
    if (rc != KILN_OK || !work) return rc;
    return f.b->internal(GF::kAiTarget, KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, creature, 0}, work);
}
void test_ai_target_internal_backlog_key_aliases() {
    Fixture f; target_entities(f);
    const auto owner = f.mod("ordered-preferrer");
    f.world.max_open = 1;
    f.put(f.mod("filler"), GF::kScaleX, 12, 3);
    f.g->turn(KILN_WORLD_SERVER, ++f.steps);
    prefer_through(f, owner, 11, 200);  // internal work uses key b = 0, waiting behind the full tracked queue
    check(f.b->waiting() == 1 && f.world.target(11) == 0,
          "test_ai_target_internal_backlog_key_aliases: the older internal preference waits in the common backlog");
    const auto key = Creatures::key(11, f.world.ents.at(11).gen);  // a Gate key of that same creature with a generation
    KilnGateBindWrite w{};
    w.bind = KILN_GATE_BIND_ONCE, w.field = GF::kAiTarget, w.step = f.steps;
    w.value = vi(300), w.source = ks("ordered Gate write");
    KilnGateBindEffect e{};
    e.size = sizeof e, e.event = KILN_GATE_EFFECT_APPLY, e.flags = KILN_GATE_EFFECT_F_WRITE_SCALAR;
    e.session = f.world.session, e.mod = ks("ordered-gate"), e.expected = vi(0);
    KilnGateResult out{};
    out.size = sizeof out, out.outcome = KILN_GATE_APPLIED;
    f.world.in_writes = true;
    const auto& d = f.b->desc();
    d.owned_effect(d.user, &key, &w, &e, &out);
    check(f.world.target(11) == 0 && f.b->waiting() == 2,
          "test_ai_target_internal_backlog_key_aliases: a generation key cannot bypass older unversioned work of its creature");
    f.world.in_writes = false;
    ticks(f, 8);
    check(f.world.target(11) == 300,
          "test_ai_target_internal_backlog_key_aliases: the newer Gate write applies after the older internal preference");
}

void test_ai_target_internal_prefer_noted_keep() {
    Fixture f; target_entities(f);
    const auto m = f.mod("preferrer");
    f.world.game_select(11, 100);
    f.world.game_timer(11, 17);
    check(prefer_through(f, m, 11, 200) == KILN_OK && f.world.target(11) == 100,
          "test_ai_target_internal_prefer_noted_keep: PreferTarget's claim is queued, nothing is written at submission");
    ticks(f, 3);
    check(f.world.target(11) == 200 && f.world.timer(11) == INT64_MAX,
          "test_ai_target_internal_prefer_noted_keep: it applies through the binder's tracked pair write");
    const auto j = journal(*f.g, "frame[e:11].ai.target");
    check(has(j, "preferrer") && has(j, "\"removal\":\"keep\"") && has(j, "\"via\":\"prefer\"") &&
              has(j, "\"label\":\"CreatureRef.PreferTarget\""),
          "test_ai_target_internal_prefer_noted_keep: the calling mod's note is a ONCE row with removal KEEP");
    // the owner's removal: kiln.creatures releases its claim (the selection stays), the Gate keeps its row
    check(prefer_through(f, m, 11, 0, true) == KILN_OK, "test_ai_target_internal_prefer_noted_keep: release accepted");
    f.core.revoke(m);
    ticks(f, 8);
    check(f.world.target(11) == 200 && f.world.timer(11) == 0 &&
              has(report(*f.g), R"({"mod":"preferrer","ref":"frame[e:11].ai.target","outcome":"kept")"),
          "test_ai_target_internal_prefer_noted_keep: the owner's removal keeps the selection and lets the timer go");
}

// Game update 27054986 over the real Gate: the field's mapping follows the build's layout (unknown: gate:unmapped with its
// reason in resolve and an immediate refusal, transform fields untouched), and on server 27054986's components (DynamicAggro
// 0xaf0) a Gate write, the shelter's forget and PreferTarget apply at that build's offsets.
void test_ai_target_layout_per_build() {
    {
        const AT::Layout unknown{};
        const std::string why = "kiln.types is not loaded";
        Fixture f({}, nullptr, KILN_OK, &unknown, why);
        target_entities(f);
        const auto m = f.mod("layout-unknown");
        KilnGateField field{};
        field.size = sizeof field;
        f.g->resolve(ks("frame[e:11].ai.target"), &field, nullptr);
        const std::string reason = "gate:unmapped: ai.target: no layout for this build: " + why;
        check(field.mapping == KILN_REGISTRY_UNMAPPED && std::string(field.reason) == reason,
              "test_ai_target_layout_per_build: an unknown layout maps the field gate:unmapped with the reason (" +
                  std::string(field.reason) + ")");
        const auto marks = f.world.target_marks;
        f.world.game_select(11, 100);
        const auto r = res(*f.g, f.put_target(m, 11, vi(200)));
        ticks(f, 3);
        check(r.outcome == KILN_GATE_REFUSED && std::string(r.reason) == reason && f.world.target(11) == 100 &&
                  f.world.target_marks == marks && f.world.target_pair_submitted == 0,
              "test_ai_target_layout_per_build: a write is refused at once with that reason, nothing submitted");
        const auto combat = f.core.make("service:kiln-combat");
        check(forget_through(f, combat, 11, {sheltered_by(200, {{1, m}})}) == KILN_ERR_UNAVAILABLE &&
                  prefer_through(f, m, 11, 200) == KILN_ERR_UNAVAILABLE,
              "test_ai_target_layout_per_build: the shelter's forget and PreferTarget are refused (ready says why)");
        const auto transform = f.put(m, GF::kScaleX, 11, 1.5);
        ticks(f, 2);
        check(res(*f.g, transform).outcome == KILN_GATE_APPLIED && f.world.get(11, GF::kScaleX) == 1.5,
              "test_ai_target_layout_per_build: transform fields are unaffected");
    }
    {
        gfx::g_build = &aibuilds::kNew;  // server 27054986's creatures, and its reflection's layout
        {
            Fixture f;
            target_entities(f);
            check(f.world.ents.at(11).aggro.size() == 0xaf0, "test_ai_target_layout_per_build: 27054986's DynamicAggro is 0xaf0");
            KilnGateField field{};
            field.size = sizeof field;
            f.g->resolve(ks("frame[e:11].ai.target"), &field, nullptr);
            check(field.mapping == KILN_REGISTRY_MAPPED, "test_ai_target_layout_per_build: 27054986's layout maps the field");
            const auto m = f.mod("layout-new");
            const auto once = f.put_target(m, 11, vi(300));
            ticks(f, 3);
            check(res(*f.g, once).outcome == KILN_GATE_APPLIED && f.world.target(11) == 300,
                  "test_ai_target_layout_per_build: a Gate write applies on 27054986");
            int64_t timer = 0;
            const auto h = f.pin_target(m, 11, vi(200));
            ticks(f, 3);
            std::memcpy(&timer, f.world.ents.at(11).aggro.data() + 0xae0, 8);
            check(h && f.world.target(11) == 200 && timer == INT64_MAX,
                  "test_ai_target_layout_per_build: a pin holds the switch timer at +0xae0 on 27054986");
            f.g->release(m, h, KILN_GATE_REMOVAL_KEEP);
            ticks(f, 4);
            const auto combat = f.core.make("service:kiln-combat");
            const uint32_t player = 200;
            std::memcpy(f.world.ents.at(11).aggro.data() + 3 * 0x1a8 + 0x34, &player, 4);
            std::memset(f.world.ents.at(11).aggro.data() + 0x9f0 + 3 * 0x28 + 8, 0x5a, 8);
            check(forget_through(f, combat, 11, {sheltered_by(200, {{1, m}})}) == KILN_OK,
                  "test_ai_target_layout_per_build: the shelter's forget is accepted on 27054986");
            ticks(f, 3);
            const auto& a = f.world.ents.at(11).aggro;
            check(slot_entity(f, 11, 3) == 0 &&
                      std::all_of(a.begin() + 3 * 0x1a8, a.begin() + 4 * 0x1a8, [](uint8_t b) { return b == 0; }) &&
                      std::all_of(a.begin() + 0x9f0 + 3 * 0x28 + 8, a.begin() + 0x9f0 + 3 * 0x28 + 16,
                                  [](uint8_t b) { return b == 0; }) &&
                      f.world.target(11) == 0,
                  "test_ai_target_layout_per_build: it resets slot 3 (0x1a8 bytes at +0x4f8) and its next check at +0xa80, "
                  "and drops the selection, on 27054986");
            check(prefer_through(f, m, 11, 300) == KILN_OK, "test_ai_target_layout_per_build: PreferTarget accepted on 27054986");
            ticks(f, 3);
            std::memcpy(&timer, f.world.ents.at(11).aggro.data() + 0xae0, 8);
            check(f.world.target(11) == 300 && timer == INT64_MAX,
                  "test_ai_target_layout_per_build: PreferTarget selects and arms the timer at +0xae0 on 27054986");
        }
        gfx::g_build = &aibuilds::kOld;
    }
}

void test_ai_target_after_programs_and_world_change() {
    {
        Fixture f; target_entities(f); const auto m = f.mod("after-programs"); const auto h = f.pin_target(m, 11, vi(200)); ticks(f, 3);
        f.world.game_target_entity = 11; f.world.game_target_value = 300;
        int held = 0; for (int i = 0; i < 4; ++i) { f.tick(); held += f.world.target(11) == 200 && f.world.timer(11) == INT64_MAX; }
        check(h && held == 4 && !f.b->pre_fallback(), "test_ai_target_after_programs_and_world_change: game overwrites are reasserted after programs every step");
        f.world.game_target_entity = 0; f.g->release(m, h, KILN_GATE_REMOVAL_REVERT); ticks(f, 8);
        if (f.world.target(11) != 300 || f.world.timer(11) != 0) {
            const auto evidence = nlohmann::json::parse(journal(*f.g, "frame[e:11].ai.target"), nullptr, false);
            std::fprintf(stderr, "queued hold removal: expected target=300/timer=0, actual target=%u/timer=%lld\nreceipt evidence: %s\n",
                         f.world.target(11), static_cast<long long>(f.world.timer(11)), evidence.dump().c_str());
        }
        check(f.world.target(11) == 300 && f.world.timer(11) == 0,
              "test_ai_target_after_programs_and_world_change: removal restores the actual game value beneath queued hold reassertions");
    }
    {
        Fixture f; target_entities(f); const auto m = f.mod("fallback"); f.world.worker_holds = true;
        f.world.game_target_entity = 11; f.world.game_target_value = 300; const auto h = f.pin_target(m, 11, vi(200)); ticks(f, 6);
        check(h && f.b->pre_fallback() && f.world.target(11) == 200 && f.world.timer(11) == INT64_MAX,
              "test_ai_target_after_programs_and_world_change: wrong-thread hold point selects the existing documented Pre fallback");
    }
    {
        Fixture f; target_entities(f); const auto m = f.mod("new-world");
        const auto ticket = f.put_target(m, 11, vi(200)); ++f.steps; f.g->turn(KILN_WORLD_SERVER, f.steps);
        f.g->world_stopping(KILN_WORLD_SERVER); f.b->world_changing(); f.world.stop();
        f.world.session = 2; f.world.spawn(11, 1.0, 2); f.g->world_started(KILN_WORLD_SERVER, f.world.session); ticks(f, 3);
        const auto old = res(*f.g, ticket);
        check(old.outcome == KILN_GATE_DROPPED && f.world.target(11) == 0 && f.world.timer(11) == 0,
              "test_ai_target_after_programs_and_world_change: old queued work cannot select or disarm in the next world");
        const auto fresh = f.put_target(m, 11, vi(300)); ticks(f, 2);
        check(res(*f.g, fresh).outcome == KILN_GATE_APPLIED && f.world.target(11) == 300,
              "test_ai_target_after_programs_and_world_change: new world accepts fresh work independent of stale receipts");
    }
}

void test_reads_and_budget() {
    kiln::gate::Config cfg;
    cfg.frame_reads = 5;
    Fixture f(cfg);
    const KilnOwner m = f.mod("reader");
    KilnGateField fd{};
    fd.size = sizeof fd;
    KilnGateKey key{};
    check(f.g->resolve(ks("frame[e:12.5].transform.scale.y"), &fd, &key) == KILN_OK && fd.space == KILN_GATE_SPACE_FRAME &&
              key.a == 12 && key.b == 5 && fd.id == f.b->field(GF::kScaleY),
          "resolve: frame[e:12.5].transform.scale.y is a frame field with an entity key");
    check(f.g->resolve(ks("frame[e:12.5].transform.position.x"), &fd, &key) == KILN_OK && std::string(fd.reason).find("gate:unproven") == 0,
          "position fields resolve with their reason (unproven: the teleport action moves things)");
    KilnContentValue v{};
    check(f.g->read(m, f.b->field(GF::kScaleY), &key, &v) == KILN_OK && v.f == 2.0, "read on the world thread: live (2.0)");
    // frame leases: a const pointer into the component's memory, counted against the owner's budget
    KilnGateFrame fr{};
    fr.size = sizeof fr;
    check(f.g->frame_open(m, KILN_WORLD_SERVER, &fr) == KILN_OK && fr.reads_left == 5, "frame_open: a lease with the budget's share");
    const void* p = nullptr;
    uint32_t size = 0;
    check(f.g->frame_component(&fr, 11, GF::kCurrentTransform, &p, &size) == KILN_OK && p == f.world.ents[11].t && size == GF::kTransformSize,
          "frame_component: the live component itself (no copy)");
    check(f.g->frame_component(&fr, 99, GF::kCurrentTransform, &p, &size) == KILN_ERR_NOT_FOUND && !p, "an entity without it: NOT_FOUND");
    for (int i = 0; i < 6; ++i) f.g->frame_component(&fr, 11, GF::kCurrentTransform, &p, &size);
    check(p != nullptr, "over the budget (soft, the default Q4): still read, counted");
    f.g->frame_close(&fr);
    check(f.core.logged("read more than 5 components in one step (frame budget, soft: counted)"), "over the budget: a warning once");
    // strict (the operator's switch)
    kiln::gate::Config strict;
    strict.frame_reads = 3;
    strict.frame_hard = true;
    Fixture h(strict);
    const KilnOwner m2 = h.mod("greedy");
    KilnGateFrame f2{};
    f2.size = sizeof f2;
    h.g->frame_open(m2, KILN_WORLD_SERVER, &f2);
    int ok = 0, refused = 0;
    for (int i = 0; i < 6; ++i) (h.g->frame_component(&f2, 11, GF::kCurrentTransform, &p, &size) == KILN_OK ? ok : refused)++;
    h.g->frame_close(&f2);
    check(ok == 3 && refused == 3, "strict budget: reads past it refused (" + std::to_string(ok) + " ok, " + std::to_string(refused) + " refused)");
    // the program slots read through the Gate (Q6: counted, never queued)
    f.world.slots = R"([{"program":"mymod_grow","mod":"mymod","writes":42}])";
    char buf[256];
    size_t len = 0;
    check(f.g->read_json(m, ks("frame[world].programSlots"), buf, sizeof buf, &len) == KILN_OK && has(buf, "\"mymod_grow\""),
          "frame[world].programSlots: the declared programs' write slots, read through the Gate");
    check(f.g->read_json(m, ks("frame[world].trackedWrites"), buf, sizeof buf, &len) == KILN_OK && has(buf, "\"oldscaler\""),
          "frame[world].trackedWrites: the old paths' tracked writes per mod and component");
}

void test_writes_once_per_step() {
    Fixture f;
    const KilnOwner a = f.mod("grower"), b = f.mod("shrinker");
    f.g->set_mod_order(ks(R"([{"mod":"grower","gate":1},{"mod":"shrinker","gate":1}])"));
    const uint64_t t1 = f.put(a, GF::kScaleX, 11, 1.5);
    check(t1 != 0 && f.world.get(11, GF::kScaleX) == 1.0, "a frame write is queued, not applied at the call");
    f.tick();  // turn: PENDING, the tracked write submitted; the step: applied after the game's programs
    check(res(*f.g, t1).outcome == KILN_GATE_PENDING && f.world.get(11, GF::kScaleX) == 1.5,
          "the turn hands it to the tracked write (PENDING); the step applies it (1.5)");
    f.tick();  // Pre: the tracked write's result -> complete
    const KilnGateResult r1 = res(*f.g, t1);
    check(r1.outcome == KILN_GATE_APPLIED && r1.before.f == 1.0 && r1.after.f == 1.5, "the next Pre: APPLIED, before 1.0 after 1.5");
    check(f.world.queued.empty(), "applied once: no write repeats it");
    // two mods in one turn: one tracked write of the composed value, load order (shrinker last wins), sameTurn
    const uint64_t ta = f.put(a, GF::kScaleY, 11, 3.0), tb = f.put(b, GF::kScaleY, 11, 0.5);
    f.tick();
    check(f.world.get(11, GF::kScaleY) == 0.5, "two owners, one turn: the later in load order wins (0.5)");
    f.tick();
    check(res(*f.g, tb).outcome == KILN_GATE_APPLIED && (res(*f.g, ta).flags & KILN_GATE_RESULT_SAME_TURN), "both APPLIED, flagged sameTurn");
    check(has(report(*f.g), R"("winner":"shrinker","loser":"grower")"), "the report names winner and loser");
    check(has(journal(*f.g, "frame[e:11].transform.scale.y"), "shrinker"), "the field's journal names its writers");
    // relative ops on the value beneath
    const uint64_t tm = f.put(a, GF::kScaleZ, 12, 2.0, 0, KILN_GATE_OP_MUL);
    f.tick();
    f.tick();
    check(f.world.get(12, GF::kScaleZ) == 4.0 && res(*f.g, tm).after.f == 4.0, "mul 2 on 2.0: 4.0");
    // refusals: an unproven position, a stale key, a gone entity, no write list
    const uint64_t tp = f.put(a, GF::kPosX, 11, 5.0);
    const uint64_t ts = f.put(a, GF::kScaleX, 12, 1.0, 4);  // generation 4: entity 12 is generation 5 now
    const uint64_t tr = f.put(a, GF::kScaleX, 11, -1.0);
    f.tick();
    check(res(*f.g, tp).outcome == KILN_GATE_REFUSED && has(res(*f.g, tp).reason, "gate:unproven"), "position: refused gate:unproven");
    check(res(*f.g, ts).outcome == KILN_GATE_DROPPED && has(res(*f.g, ts).reason, "gate:stale_key"), "another generation: DROPPED gate:stale_key");
    check(res(*f.g, tr).outcome == KILN_GATE_REFUSED && has(res(*f.g, tr).reason, "gate:range"), "outside the schema range: gate:range");
    f.world.writable = false;
    const uint64_t tw = f.put(a, GF::kScaleX, 11, 1.25);
    f.tick();
    check(res(*f.g, tw).outcome == KILN_GATE_REFUSED && has(res(*f.g, tw).reason, "gate:unmapped: no loaded mod lists CurrentTransform"),
          "no write list: refused, saying what to add");
    f.world.writable = true;
    // revert on removal: the mod's frame writes come back (compare-before-write)
    Fixture r;
    const KilnOwner m = r.mod("temp");
    r.put(m, GF::kScaleZ, 12, 3.0);
    r.tick();
    r.tick();
    check(r.world.get(12, GF::kScaleZ) == 3.0, "temp wrote 3.0");
    r.core.revoke(m);
    r.tick();  // the turn reverts (a tracked write of the value before)
    r.tick();
    check(r.world.get(12, GF::kScaleZ) == 2.0, "the mod's removal reverts its frame write (2.0)");
}

// fix-entityref-key (INT3b): Kiln.Gate's GateKey.Of(EntityRef) sends the ref's serial, a Kiln identity stamp
// (core/src/entity_stamp.h), in the key's b. frame takes it whole: the entity's while it carries that stamp now (a spawn's
// is asked once per generation), a stale ref DROPPED gate:stale_key; e:<id> and e:<id>.<generation> unchanged
void test_entity_ref_keys() {
    Fixture f;
    const KilnOwner a = f.mod("grower");
    const uint64_t s1 = 3ull << 60 | 0x0123456789abcdefull;  // kiln.spawn's stamp of a SpawnTime
    KilnObjectRef opened{};
    opened.generation = 0;
    f.world.spawn(5000, 1.0, GT::Host::opened(opened, 0).generation);
    f.world.ents[5000].stamp = s1;
    KilnGateField fd{};
    fd.size = sizeof fd;
    KilnGateKey k{};
    const std::string r = "frame[e:5000." + std::to_string(s1) + "].transform.scale.x";
    check(f.g->resolve(ks(r), &fd, &k) == KILN_OK && k.a == 5000 && k.b == s1, "frame[e:<id>.<serial>] resolves with the serial whole");
    check(f.g->resolve(ks("frame[e:5000." + std::to_string(2ull << 60 | 9) + "].transform.scale.x"), &fd, &k) != KILN_OK &&
              f.g->resolve(ks("frame[e:5000.99999999999999999999999].transform.scale.x"), &fd, &k) != KILN_OK,
          "an item's stamp or a number past 64 bits names no frame key");
    const uint64_t t1 = f.put(a, GF::kScaleX, 5000, 1.5, s1);
    f.tick();
    f.tick();
    check(res(*f.g, t1).outcome == KILN_GATE_APPLIED && f.world.get(5000, GF::kScaleX) == 1.5,
          std::string("a write through the EntityRef key applies (1.5, ") + res(*f.g, t1).reason + ")");
    KilnGateHold h = hd(f.b->field(GF::kScaleY), KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, 5000, s1}, KILN_GATE_PIN, vf(2.0));
    KilnHandle hh = 0;
    check(f.g->hold(a, &h, &hh, nullptr) == KILN_OK && hh, "a pin through the EntityRef key");
    for (int i = 0; i < 4; ++i) f.tick();
    const int calls = f.world.stamp_calls;
    for (int i = 0; i < 4; ++i) f.tick();
    check(f.world.get(5000, GF::kScaleY) == 2.0 && f.world.stamp_calls == calls,
          "held at 2.0; the spawn's stamp is not asked again for its generation (" + std::to_string(f.world.stamp_calls) + " calls)");
    // the id is another spawn's now: the old ref is stale, its pin gone, the new entity untouched
    opened.generation = 1;  // specifically the first reuse: must not hit generation 0's cached stamp
    f.world.spawn(5000, 1.0, GT::Host::opened(opened, 0).generation);
    f.world.ents[5000].stamp = 3ull << 60 | 0x0123456789abcdf0ull;
    const uint64_t t2 = f.put(a, GF::kScaleX, 5000, 3.0, s1);
    f.tick();
    f.tick();
    // Terminal results retire after two reads. Read once: check's diagnostic argument may be evaluated first.
    const auto stale = res(*f.g, t2);
    check(stale.outcome == KILN_GATE_DROPPED && has(stale.reason, "gate:stale_key") && f.world.get(5000, GF::kScaleX) == 1.0 &&
              f.world.get(5000, GF::kScaleY) == 1.0,
          std::string("a stale EntityRef key: DROPPED gate:stale_key, the new entity untouched (") + stale.reason + ")");
    // a player's: the session in its slot decides, not the generation
    const uint64_t p1 = 1ull << 60 | 0x0800015400001b5bull;
    f.world.spawn(16, 1.0, 1);
    f.world.ents[16].stamp = p1;
    const uint64_t t3 = f.put(a, GF::kScaleZ, 16, 1.25, p1);
    f.tick();
    f.tick();
    check(res(*f.g, t3).outcome == KILN_GATE_APPLIED && f.world.get(16, GF::kScaleZ) == 1.25, "a player's EntityRef key applies (1.25)");
    f.world.ents[16].stamp = 1ull << 60 | 0x0800015800002000ull;  // the slot's next session, same generation
    const uint64_t t4 = f.put(a, GF::kScaleZ, 16, 0.5, p1);
    f.tick();
    f.tick();
    check(res(*f.g, t4).outcome == KILN_GATE_DROPPED && has(res(*f.g, t4).reason, "gate:stale_key") && f.world.get(16, GF::kScaleZ) == 1.25,
          "a reused slot's old ref: DROPPED gate:stale_key");
    f.g->release(a, hh, 0);
}

void test_holds_after_programs() {
    Fixture f;
    const KilnOwner m = f.mod("pinner");
    f.world.game_scale_x_every_step = 12;  // the game's own program sets entity 12's scale.x to 1 every step
    KilnGateHold h = hd(f.b->field(GF::kScaleX), KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, 12, 0}, KILN_GATE_PIN, vf(2.5));
    KilnHandle hh = 0;
    uint64_t ht = 0;
    check(f.g->hold(m, &h, &hh, &ht) == KILN_OK && hh, "a pin hold of a frame field");
    int held = 0;
    for (int i = 0; i < 6; ++i) {
        f.tick();
        held += f.world.get(12, GF::kScaleX) == 2.5;
    }
    check(held >= 5, "the hold is re-applied after the game's programs every step (" + std::to_string(held) + " of 6 steps end at 2.5)");
    check(f.world.now_writes >= 4 && !f.b->pre_fallback(), "inside the write program, at the after-programs point (" +
          std::to_string(f.world.now_writes) + " writes there)");
    check(has(journal(*f.g, "frame[e:12].transform.scale.x"), "\"game\""), "the game's own changes are coalesced in the journal");
    f.g->release(m, hh, KILN_GATE_REMOVAL_DEFAULT);
    f.world.game_scale_x_every_step = 0;
    f.tick();
    f.tick();
    f.tick();
    check(f.world.get(12, GF::kScaleX) == 1.0, "released: the value beneath the hold comes back (the game's 1.0)");
    const KilnGateStatus st = [&] {
        KilnGateStatus s{};
        s.size = sizeof s;
        f.g->status(&s);
        return s;
    }();
    check(st.holds == 0, "no hold left after the release");
}

void test_old_paths_noted_and_teleport() {
    Fixture f;
    const KilnOwner old = f.mod("oldscaler");
    // World.SetTransformScale of an old mod: its tracked write ran as today; kiln.world tells the Gate what changed
    uint8_t before[GF::kTransformSize], after[GF::kTransformSize];
    std::memcpy(before, f.world.ents[11].t, sizeof before);
    std::memcpy(after, before, sizeof after);
    GF::field_set(after, sizeof after, GF::kScaleX, 1.25);
    GF::field_set(after, sizeof after, GF::kScaleY, 1.25);
    std::memcpy(f.world.ents[11].t, after, sizeof after);
    // SetTransformScale writes Scale3 (12 bytes) at 0x28: before/after are those bytes only
    f.b->note_old_write(old, 11, 0x28, before + 0x28, after + 0x28, 12, "World.SetTransformScale");
    f.b->note_old_write(f.svc, 11, 0, before, after, GF::kTransformSize, "kiln.world itself");  // the service's own: not noted
    f.b->note_old_write(old, 11, 0x2c, before + 0x2c, after + 0x2c, 4, "World.WriteAt");  // scale.y alone: noted again below
    f.tick();
    check(f.b->notes() == 3, "the fields each write named and changed are noted (scale.x, scale.y; then scale.y), none for the service's own");
    const std::string j = journal(*f.g, "frame[e:11].transform.scale.x");
    check(has(j, "oldscaler") && has(j, "World.SetTransformScale"), "the journal names the old mod and its API: " + j.substr(0, 200));
    // its removal reverts it (owner rule: old paths are owned and revertible)
    f.core.revoke(old);
    f.tick();
    f.tick();
    check(f.world.get(11, GF::kScaleX) == 1.0, "the old mod's removal reverts what it wrote (1.0)");
    // teleport: an action, pending, with its receipt
    const KilnOwner m = f.mod("mover");
    KilnGateWrite w = wr(f.b->field(GF::kTeleport), KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, 12, 0}, KilnContentValue{},
                         KILN_GATE_OP_SET, KILN_GATE_ACTION);
    w.json = ks(R"({"to": [10, 20, 30], "yaw": 90})");
    uint64_t t = 0;
    f.g->write(m, &w, &t);
    f.tick();
    check(f.world.teleports.size() == 1 && f.world.teleports[0].r.target.y == 20 && (f.world.teleports[0].r.flags & KILN_TELEPORT_FIND_GROUND) &&
              (f.world.teleports[0].r.flags & KILN_TELEPORT_FACE_YAW) && f.world.teleports[0].r.yaw_deg == 90,
          "the turn runs kiln.world's teleport with the arguments");
    check(res(*f.g, t).outcome == KILN_GATE_PENDING, "PENDING until the game moved it");
    KilnTeleportResult tr{};
    tr.size = sizeof tr;
    tr.entity = 12;
    tr.status = KILN_TELEPORT_MOVED;
    tr.position = KilnVec3{10, 20.5, 30};
    tr.distance = 0.5;
    tr.steps = 3;
    f.world.teleports[0].r.callback(&tr, f.world.teleports[0].r.user);
    f.tick();
    size_t len = 0;
    char buf[256];
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && f.store->receipt_json(t, buf, sizeof buf, &len) == KILN_OK &&
              has(buf, R"("position":[10.000000,20.500000,30.000000],"distance":0.500)"),
          "moved: APPLIED, the receipt has the position reached");
    // a bad target, refused before kiln.world sees it
    w.json = ks(R"({"to": [99999, 0, 0]})");
    f.g->write(m, &w, &t);
    f.tick();
    check(res(*f.g, t).outcome == KILN_GATE_REFUSED && has(res(*f.g, t).reason, "inside the world") && f.world.teleports.size() == 1,
          "a target outside the world: refused, no teleport");
    // an old API's teleport: noted for its mod
    KilnTeleportRequest old_tp{};
    old_tp.size = sizeof old_tp;
    old_tp.entity = 12;
    old_tp.target = KilnVec3{1, 2, 3};
    const KilnOwner oldm = f.mod("oldmover");
    f.b->note_old_teleport(oldm, old_tp, f.steps, "World.Teleport");
    size_t rl = 0;
    f.store->records_json(nullptr, 0, &rl);
    std::string rec(rl + 1, '\0');
    f.store->records_json(rec.data(), rec.size(), &rl);
    check(has(rec, R"({"action":"frame.teleport","who":"oldmover","calls":1,"noted":1,)") &&
              has(rec, R"({"action":"frame.teleport","who":"mover","calls":2,"noted":0,"refused":1,"pending":0,)"),
          "records: the old teleport noted, the Gate ones counted");
}

// Reads a Kiln service makes for a mod outside a lease (kiln.queries' rays and entity scans) count against the same
// per-step frame-read budget (review of G10: "query reads against the frame budget", kiln.internal.gate frame_charge)
void test_query_reads_charged() {
    kiln::gate::Config cfg;
    cfg.frame_reads = 10;
    Fixture f(cfg);
    const KilnOwner m = f.mod("seeker");
    check(f.g->frame_charge(m, KILN_WORLD_SERVER, 6) == KILN_OK, "an entity query's 6 origins: counted");
    KilnGateFrame fr{};
    fr.size = sizeof fr;
    check(f.g->frame_open(m, KILN_WORLD_SERVER, &fr) == KILN_OK && fr.reads_left == 4, "a lease after it gets what the queries left (4)");
    f.g->frame_close(&fr);
    check(f.g->frame_charge(m, KILN_WORLD_SERVER, 6) == KILN_OK && f.core.logged("seeker read more than 10 components in one step"),
          "past the budget (soft, the default): counted and warned once");
    f.tick();
    check(f.g->frame_charge(m, KILN_WORLD_SERVER, 10) == KILN_OK, "the next step: a fresh budget");
    check(f.g->frame_charge(0, KILN_WORLD_SERVER, 1) == KILN_ERR_INVALID_ARGUMENT, "owner 0: refused");
    kiln::gate::Config strict;
    strict.frame_reads = 3;
    strict.frame_hard = true;
    Fixture h(strict);
    const KilnOwner g = h.mod("greedy");
    check(h.g->frame_charge(g, KILN_WORLD_SERVER, 3) == KILN_OK && h.g->frame_charge(g, KILN_WORLD_SERVER, 1) == KILN_ERR_UNAVAILABLE,
          "strict (the operator's): the read past the budget is refused (the query gives nothing)");
    h.core.revoke(g);
    check(h.g->frame_charge(g, KILN_WORLD_SERVER, 1) == KILN_ERR_REVOKED, "a revoked owner: refused");
}

// A burst past kiln.world's tracked-write share (review of G10): kiln.world runs 512 requests per update and keeps at most
// 4,096 open (write_queue.h); a request without an entity generation that finds 512 or more waiting is answered DROPPED at
// once. A turn's frame writes must wait in the Gate's binder for room (carried over, FIFO, nothing refused), and leave an
// old mod's World.Write room in the next update.
void test_burst_past_the_tracked_share() {
    Fixture f;
    f.world.max_open = 4096;
    f.world.per_step = 512;
    constexpr uint32_t kBurst = 5000;
    for (uint32_t e = 1000; e < 1000 + kBurst; ++e) f.world.spawn(e);
    // two mods (the Gate takes at most 4,096 entries per mod per turn): 5,000 frame writes in one turn
    const KilnOwner m = f.mod("bulkscaler"), m2 = f.mod("bulkscaler2");
    std::vector<uint64_t> tickets;
    for (uint32_t e = 1000; e < 1000 + kBurst; ++e) tickets.push_back(f.put(e < 3500 ? m : m2, GF::kScaleX, e, 1.5));
    check(std::count(tickets.begin(), tickets.end(), 0u) == 0, "5,000 frame writes asked in one turn");
    f.tick();  // one turn: the whole burst reaches the binder (the test clock never runs out the turn budget)
    const uint64_t old = f.world.old_submit(11, 3.0);  // an old mod's World.Write in the same step, after the turn
    check(old != 0, "an old mod's World.Write is taken by kiln.world while the Gate's burst waits");
    size_t refused = 0, applied = 0;
    for (int i = 0; i < 40; ++i) f.tick();
    for (uint64_t t : tickets) {
        const KilnGateResult r = res(*f.g, t);
        refused += r.outcome == KILN_GATE_REFUSED || r.outcome == KILN_GATE_DROPPED;
        applied += r.outcome == KILN_GATE_APPLIED;
    }
    check(refused == 0 && applied == kBurst, "a 5,000-write burst: all applied over the next steps, none refused (" +
                                                 std::to_string(applied) + " applied, " + std::to_string(refused) + " refused)");
    bool all = true;
    for (uint32_t e = 1000; e < 1000 + kBurst; ++e) all = all && f.world.get(e, GF::kScaleX) == 1.5;
    check(all, "every entity of the burst ends at 1.5");
    bool old_ran = false;
    for (const auto& [t, st] : f.world.old_results) old_ran = old_ran || (t == old && st == KILN_WORLD_WRITE_DONE);
    check(old_ran && f.world.get(11, GF::kScaleX) == 3.0, "the old mod's write ran in the next update (not DROPPED behind the burst)");
    // a new server world while writes still wait in the binder: they name the old world's entities and are DROPPED
    std::vector<uint64_t> more;
    for (uint32_t e = 1000; e < 3000; ++e) more.push_back(f.put(m, GF::kScaleZ, e, 0.5));
    f.tick();
    const size_t waiting = f.b->waiting();
    f.b->world_changing();  // kiln.world's writes_world_changing (the world's setup thread)
    f.tick();
    size_t stale = 0;
    for (uint64_t t : more) stale += res(*f.g, t).outcome == KILN_GATE_DROPPED && has(res(*f.g, t).reason, "the server world changed");
    check(waiting > 0 && stale == waiting && f.b->waiting() == 0,
          "a new world: the " + std::to_string(waiting) + " writes still waiting in the binder are DROPPED (" + std::to_string(stale) + ")");
}

// The coordinator's gen-0 check (review of G10): 5,000 World.Write of an old mod without a generation in one step behave
// exactly as they did before the Gate, with or without a burst of the Gate's frame writes in the same step
void test_gen0_burst_beside_the_gate() {
    auto run = [](bool gate_burst) {
        Fixture f;
        f.world.max_open = 4096;
        f.world.per_step = 512;
        for (uint32_t e = 1000; e < 7000; ++e) f.world.spawn(e);
        const KilnOwner m = f.mod("bulkscaler"), m2 = f.mod("bulkscaler2");  // 4,096 entries per mod per turn at most
        if (gate_burst)
            for (uint32_t e = 1000; e < 6000; ++e) {
                const auto owner = e < 3500 ? m : m2;
                if (e % 2) f.put_target(owner, e, vi(12));
                else f.put(owner, GF::kScaleY, e, 1.5);
            }
        f.tick();  // the Gate's turn (Pre), then the step
        std::vector<uint64_t> t;
        for (uint32_t e = 1000; e < 6000; ++e) t.push_back(f.world.old_submit(e, 3.0));  // the old mod's handler (Post)
        for (int i = 0; i < 30; ++i) f.tick();
        if (gate_burst) check(f.world.target_pair_submitted > 0 && f.world.get(1000, GF::kScaleY) == 1.5 && f.world.target(1001) == 12,
                              "test_gen0_burst_beside_the_gate: the Gate burst really mixes transform and target pairs");
        std::map<uint64_t, uint32_t> st;
        for (const auto& [ticket, status] : f.world.old_results) st[ticket] = status;
        std::vector<int> out;  // per old write: 0 refused at submit, else its status + 1
        for (uint64_t x : t) out.push_back(x == 0 ? 0 : static_cast<int>(st.count(x) ? st[x] + 1 : 99));
        return out;
    };
    const std::vector<int> alone = run(false), beside = run(true);
    size_t refused = 0, dropped = 0, done = 0;
    for (int o : alone) refused += o == 0, dropped += o == KILN_WORLD_WRITE_DROPPED + 1, done += o == KILN_WORLD_WRITE_DONE + 1;
    check(done == 512 && refused + dropped + done == 5000,
          "5,000 old World.Write without a generation, alone: " + std::to_string(done) + " written, " + std::to_string(dropped) +
              " DROPPED, " + std::to_string(refused) + " refused (kiln.world's own bounds, as before the Gate)");
    size_t diff = 0;
    for (size_t i = 0; i < alone.size(); ++i) diff += alone[i] != beside[i];
    check(diff == 0, "beside a 5,000-write Gate burst in the same step: every old write ends exactly as alone (" +
                         std::to_string(diff) + " differ)");
}

}  // namespace

void test_missing_transform_mapping() {
    Fixture f;
    const auto owner = f.mod("missing-transform-mapping");
    kw::g_transform_source.scale = -1;
    const auto ticket = f.put(owner, GF::kScaleX, 11, 1.5);
    ticks(f, 2);
    check(res(*f.g, ticket).outcome == KILN_GATE_REFUSED && has(res(*f.g, ticket).reason, "gate:unmapped"),
          "missing scale mapping refuses the write with gate:unmapped");
    check(f.world.submitted_entities.empty(), "missing scale mapping queues no tracked writes");
    transform_fixture();
}

int main() {
    transform_fixture();
    test_missing_transform_mapping();
    test_ai_target_same_cell_backlog_order();
    test_ai_target_field_contract();
    test_ai_target_pending_once_and_game_change();
    test_ai_target_equal_pin_and_timer_release();
    test_ai_target_owner_removal_keep_drift_reload();
    test_ai_target_after_programs_and_world_change();
    test_ai_target_internal_forget_noted_keep();
    test_ai_target_internal_backlog_key_aliases();
    test_ai_target_internal_prefer_noted_keep();
    test_ai_target_layout_per_build();
    test_extra_frame_field_dispatch();
    test_extra_frame_field_shared_backlog();
    test_reads_and_budget();
    test_writes_once_per_step();
    test_entity_ref_keys();
    test_holds_after_programs();
    test_old_paths_noted_and_teleport();
    test_burst_past_the_tracked_share();
    test_gen0_burst_beside_the_gate();
    test_query_reads_charged();
    return finish("gate_frame_test");
}
