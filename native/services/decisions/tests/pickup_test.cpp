// SPDX-License-Identifier: MIT
// Host tests of the walk-over pickup producer's rules (pickup_core.h) on the real broker (queue.h): tests/run.sh.
// Sampled exposures and their keys (§4.3: PICKUP-KEYS, PICKUP-EXPOSURE at the producer), the request a visit files,
// refusal while pending and after a cancel, the permit of an allow for exactly one key, fail-open paths, the window
// samples that close an exposure, and ReevaluatePickup.
#include <cstdio>
#include <cstring>
#include <map>
#include <set>

#include "../pickup_core.h"
#include "fake_worlds.h"
#include "fake_pickup_types.h"

using namespace kiln::decisions;

static int g_pass = 0, g_fail = 0;
#define CHECK(x) ((x) ? ++g_pass : (++g_fail, std::printf("FAIL line %d: %s\n", __LINE__, #x)))

struct World {
    struct Drop {
        uint32_t receiver = 0, item = 0, amount = 0;
    };
    std::map<uint32_t, Drop> drops;
    std::map<uint32_t, Row> rows;
    std::set<uint32_t> listened;  // empty: every entity
    std::set<uint32_t> stale;     // keys whose life changed
};

static Row row_of(uint32_t e, uint64_t serial) {
    Row r;
    r.key.entity = e;
    r.key.flags = KILN_EVENT_KEY_SPAWN_TIME;
    r.key.spawn_time = 900;  // the same spawn time for every drop: never a key on its own
    r.key.life_serial = serial;
    r.has_position = 1;
    r.position[0] = e, r.position[1] = 2, r.position[2] = 3;
    return r;
}

struct Visitor {
    World& w;
    uint32_t drop = 0;
    uint64_t ep = 1, st = 10;
    bool on = true, hold_ok = true;
    // The world the visit runs in (world_gate.h); without a gate every visit is the server world's (the older tests).
    const WorldGate* gate = nullptr;
    const void* ctx = nullptr;
    uintptr_t server = 0;
    mutable int receiver_reads = 0;
    bool armed() const { return on; }
    bool server_world() const { return !gate || gate->owns(ctx, server); }
    uint32_t receiver() const { return ++receiver_reads, w.drops.count(drop) ? w.drops.at(drop).receiver : 0; }
    bool any_interest() const { return true; }
    uint32_t entity() const { return drop; }
    bool interested(uint32_t e) const { return w.listened.empty() || w.listened.count(e); }
    bool item(uint32_t* item, uint32_t* amount) const {
        if (!w.drops.count(drop)) return false;
        *item = w.drops.at(drop).item, *amount = w.drops.at(drop).amount;
        return true;
    }
    uint32_t feedback() const { return 1; }
    uint64_t epoch() const { return ep; }
    uint64_t step() const { return st; }
    bool holding() const { return hold_ok; }
    bool row(uint32_t e, uint64_t, Row* out) const {
        auto it = w.rows.find(e);
        if (it == w.rows.end()) return false;
        *out = it->second;
        return true;
    }
};

struct DropSampler {
    World& w;
    bool read(uint32_t drop, uint32_t* r, uint32_t* item, uint32_t* amount) const {
        auto it = w.drops.find(drop);
        if (it == w.drops.end()) return false;
        *r = it->second.receiver, *item = it->second.item, *amount = it->second.amount;
        return true;
    }
    bool same_life(const KilnEventEntityKey& k) const { return !w.stale.count(k.entity); }
    bool interested(uint32_t e) const { return w.listened.empty() || w.listened.count(e); }
};

static std::vector<KilnDecisionRequestV1> drain(Broker& b, uint64_t step) {
    uint64_t batch = 0;
    uint32_t n = 0, req = 0;
    b.begin_requests(&batch, &n);
    std::vector<KilnDecisionRequestV1> v(n);
    if (n) b.read_requests(batch, v.data(), n, sizeof(KilnDecisionRequestV1), &req);
    b.ack_requests(batch, step);
    return v;
}
static std::map<uint64_t, KilnDecisionOutcomeV1> outcomes(Broker& b, uint64_t step) {
    std::map<uint64_t, KilnDecisionOutcomeV1> m;
    uint64_t batch = 0;
    uint32_t n = 0, req = 0;
    b.begin_outcomes(&batch, &n);
    std::vector<KilnDecisionOutcomeV1> v(n);
    if (n && b.read_outcomes(batch, v.data(), n, sizeof(KilnDecisionOutcomeV1), &req) == KILN_OK)
        for (auto& o : v) m[o.request_id] = o;
    b.ack_outcomes(batch, step);
    return m;
}
static void answer(Broker& b, const KilnDecisionRequestV1& r, bool allow, uint64_t step) {
    KilnDecisionAnswerV1 a{};
    a.size = sizeof a, a.kind = r.kind, a.request_id = r.request_id, a.world_epoch = r.world_epoch, a.allow = allow;
    b.answer(a, nullptr, step);
}

static void test_request_and_states() {
    World w;
    Broker b;
    pickup::Exposures x;
    b.attach(9);
    w.drops[3000] = {2022, 0x2b0cf1d5, 3};
    w.rows[3000] = row_of(3000, 50);
    w.rows[2022] = row_of(2022, 51);
    Visitor v{w, 3000};

    // first visit files a request and refuses (the helper's own "nothing added")
    CHECK(x.visit(v, b) == pickup::Visit::Refuse);
    auto reqs = drain(b, 11);
    CHECK(reqs.size() == 1);
    const auto r = reqs.at(0);
    CHECK(r.kind == KILN_DECISION_WALKOVER && r.payload_bytes == sizeof(KilnPickupRequestV1));
    CHECK(r.subject.entity == 3000 && r.subject.life_serial == 50 && r.actor.entity == 2022 && r.actor.life_serial == 51);
    CHECK(r.payload.pickup.item_id == 0x2b0cf1d5 && r.payload.pickup.raw_count == 3 && r.payload.pickup.entry == 1 && r.payload.pickup.feedback == 1);
    CHECK((r.flags & KILN_DECISION_FLAG_HAS_POSITION) && r.payload.pickup.position[0] == 3000);
    CHECK(r.exposure_epoch != 0 && r.deadline_step == 12);
    // while pending: refused, nothing filed again
    CHECK(x.visit(v, b) == pickup::Visit::Refuse && b.counters().filed == 1);
    // canceled: suppressed for this exposure
    answer(b, r, false, 11);
    CHECK(x.visit(v, b) == pickup::Visit::Refuse && x.visit(v, b) == pickup::Visit::Refuse && b.counters().filed == 1);
    pickup::Exposure e;
    CHECK(x.get(3000, &e) && e.state == pickup::State::Suppressed);

    // ReevaluatePickup reopens it with a new epoch: the next visit asks again
    const uint64_t old_epoch = e.exposure_epoch;
    CHECK(x.reopen(3000, 2022) == 1);
    CHECK(x.reopen(3000, 2022) == 0);  // open now: nothing more to reset
    CHECK(x.visit(v, b) == pickup::Visit::Refuse && b.counters().filed == 2);
    auto r2 = drain(b, 12).at(0);
    CHECK(r2.exposure_epoch > old_epoch);
    // allowed: a one-shot permit for this key. Chapter 07 §4.3: "After a Pre allow, a one-shot permit runs the original
    // only for that complete key on the next fresh visit." The helper runs once; a further visit is no longer let
    // through on this answer (test_permit_is_one_shot).
    answer(b, r2, true, 12);
    CHECK(x.visit(v, b) == pickup::Visit::Pass && x.stats.permitted.load() == 1);
    // a partial grant changes the amount: a new exposure and a new decision (the permit does not carry over)
    w.drops[3000].amount = 1;
    CHECK(x.visit(v, b) == pickup::Visit::Refuse && b.counters().filed == 3);
    auto r3 = drain(b, 13).at(0);
    CHECK(r3.payload.pickup.raw_count == 1 && r3.exposure_epoch > r2.exposure_epoch);
}

static void test_keys_never_cross() {
    // PICKUP-KEYS at the producer: two drops of the same item and the same spawn time, one receiver; permitting one
    // never permits the other
    World w;
    Broker b;
    pickup::Exposures x;
    b.attach(9);
    w.drops[3000] = {2022, 0x2b0cf1d5, 3};
    w.drops[3001] = {2022, 0x2b0cf1d5, 3};
    w.rows[3000] = row_of(3000, 60);
    w.rows[3001] = row_of(3001, 61);
    w.rows[2022] = row_of(2022, 51);
    Visitor a{w, 3000}, c{w, 3001};
    CHECK(x.visit(a, b) == pickup::Visit::Refuse && x.visit(c, b) == pickup::Visit::Refuse);
    auto reqs = drain(b, 11);
    CHECK(reqs.size() == 2 && reqs[0].subject.life_serial != reqs[1].subject.life_serial);
    CHECK(reqs.size() == 2 && reqs[0].subject.spawn_time == reqs[1].subject.spawn_time && reqs[0].exposure_epoch != reqs[1].exposure_epoch);
    answer(b, reqs.at(0), true, 11);
    CHECK(x.visit(a, b) == pickup::Visit::Pass);
    CHECK(x.visit(c, b) == pickup::Visit::Refuse);  // the other drop is still held
    answer(b, reqs.at(1), false, 11);
    // the canceled drop stays refused; the permitted one's permit is spent (chapter 07 §4.3: "a one-shot permit runs
    // the original only for that complete key on the next fresh visit"): its next attempt is a new decision
    CHECK(x.visit(c, b) == pickup::Visit::Refuse && x.visit(a, b) == pickup::Visit::Refuse && b.counters().filed == 3);
    // a second receiver on the permitted drop is another key: a new decision
    w.rows[2023] = row_of(2023, 52);
    w.drops[3000].receiver = 2023;
    CHECK(x.visit(a, b) == pickup::Visit::Refuse && b.counters().filed == 4);
}

static void test_samples_close_exposures() {
    // PICKUP-EXPOSURE at the producer: receiver 0 at a sample closes the exposure; the next contact is a new epoch, and
    // the old cancel does not suppress it
    World w;
    Broker b;
    pickup::Exposures x;
    DropSampler s{w};
    b.attach(9);
    w.drops[3000] = {2022, 0x2b0cf1d5, 3};
    w.rows[3000] = row_of(3000, 50);
    w.rows[2022] = row_of(2022, 51);
    Visitor v{w, 3000};
    CHECK(x.visit(v, b) == pickup::Visit::Refuse);
    auto r = drain(b, 11).at(0);
    answer(b, r, false, 11);
    CHECK(x.visit(v, b) == pickup::Visit::Refuse);  // suppressed
    x.sample(1, 11, b, s, false);
    CHECK(x.size() == 1);  // nothing changed: the suppression stays
    w.drops[3000].receiver = 0;
    x.sample(1, 12, b, s, false);
    CHECK(x.size() == 0);
    w.drops[3000].receiver = 2022;
    CHECK(x.visit(v, b) == pickup::Visit::Refuse && b.counters().filed == 2);
    auto r2 = drain(b, 13).at(0);
    CHECK(r2.exposure_epoch > r.exposure_epoch);
    // a pending hold whose drop goes is completed (StaleEntity), not left to time out
    w.drops.erase(3000);
    x.sample(1, 13, b, s, true);
    auto out = outcomes(b, 13);
    CHECK(out.count(r2.request_id) && out[r2.request_id].status == KILN_DECISION_STALE_ENTITY && x.size() == 0);
    // another life of the receiver at window_begin closes it too
    w.drops[3000] = {2022, 0x2b0cf1d5, 3};
    CHECK(x.visit(v, b) == pickup::Visit::Refuse);
    auto r3 = drain(b, 14).at(0);
    w.stale.insert(2022);
    x.sample(1, 14, b, s, false);  // window_end: lives are not asked
    CHECK(x.size() == 1);
    x.sample(1, 15, b, s, true);
    out = outcomes(b, 15);
    CHECK(x.size() == 0 && out.count(r3.request_id) && out[r3.request_id].status == KILN_DECISION_STALE_ENTITY);
    w.stale.clear();
    // nobody listens any more: a pending hold is released, a suppression forgotten
    CHECK(x.visit(v, b) == pickup::Visit::Refuse);
    auto r4 = drain(b, 16).at(0);
    w.listened = {9999};
    x.sample(1, 16, b, s, true);
    out = outcomes(b, 16);
    CHECK(x.size() == 0 && out.count(r4.request_id) && out[r4.request_id].status == KILN_DECISION_CAPABILITY_RELEASED);
    // a filter that names neither the receiver nor the drop: no hold at all
    CHECK(x.visit(v, b) == pickup::Visit::Pass && x.size() == 0);
    w.listened = {3000};  // the drop named: held
    CHECK(x.visit(v, b) == pickup::Visit::Refuse);
}

static void test_fail_open() {
    World w;
    Broker b;
    pickup::Exposures x;
    b.attach(9);
    w.drops[3000] = {2022, 0x2b0cf1d5, 3};
    w.rows[3000] = row_of(3000, 50);
    Visitor v{w, 3000};
    // no row for the receiver yet: pass, counted
    CHECK(x.visit(v, b) == pickup::Visit::Pass && x.stats.misses.load() == 1 && x.size() == 0);
    w.rows[2022] = row_of(2022, 51);
    // over budget / unread outcomes
    v.hold_ok = false;
    CHECK(x.visit(v, b) == pickup::Visit::Pass && x.size() == 0);
    v.hold_ok = true;
    // disarmed
    v.on = false;
    CHECK(x.visit(v, b) == pickup::Visit::Pass);
    v.on = true;
    // receiver 0: the helper is not for anyone
    w.drops[3000].receiver = 0;
    CHECK(x.visit(v, b) == pickup::Visit::Pass);
    w.drops[3000].receiver = 2022;
    // no consumer: this exposure fails open (released), the helper runs
    Broker lonely;
    pickup::Exposures y;
    CHECK(y.visit(v, lonely) == pickup::Visit::Pass && y.visit(v, lonely) == pickup::Visit::Pass);
    // a timeout releases it the same way
    CHECK(x.visit(v, b) == pickup::Visit::Refuse);
    b.window_begin(1, 13);  // capture 10 + 3
    CHECK(x.visit(v, b) == pickup::Visit::Pass && x.stats.released.load() == 1);
}

static void test_reset_after_answer_before_next_visit() {
    World w;
    Broker b;
    pickup::Exposures x;
    b.attach(9);
    w.drops[3000] = {2022, 0x2b0cf1d5, 3};
    w.rows[3000] = row_of(3000, 50);
    w.rows[2022] = row_of(2022, 51);
    Visitor v{w, 3000};
    CHECK(x.visit(v, b) == pickup::Visit::Refuse);
    auto r = drain(b, 11).at(0);
    CHECK(x.reopen(3000, 2022, b) == 0); // genuinely pending: cannot reset
    answer(b, r, false, 11);
    // A completion handler resets immediately in Pre, before the range helper
    // visits again. The completed veto must already count as suppression.
    CHECK(x.reopen(3000, 2022, b) == 1);
    CHECK(x.visit(v, b) == pickup::Visit::Refuse && b.counters().filed == 2);
    auto again = drain(b, 11);
    CHECK(again.size() == 1 && again[0].exposure_epoch > r.exposure_epoch);
}

// A hosting game client: drop 3000 and receiver 2022 exist with the same ids in the server, client and prediction
// worlds; a joined client has no server world. Only the server world's own visits reach the exposures and the broker.
static void test_other_worlds_pass() {
    FakeWorlds fw;
    World w;
    Broker b;
    pickup::Exposures x;
    b.attach(9);
    w.drops[3000] = {2022, 0x2b0cf1d5, 3};
    w.rows[3000] = row_of(3000, 50);
    w.rows[2022] = row_of(2022, 51);
    Visitor v{w, 3000};
    v.gate = &fw.gate;
    v.server = fw.server_world();
    v.ctx = fw.ctx_server;
    CHECK(x.visit(v, b) == pickup::Visit::Refuse && b.counters().filed == 1);  // pending in the server world
    const int reads = v.receiver_reads;
    for (const void* other : {static_cast<const void*>(fw.ctx_client), static_cast<const void*>(fw.ctx_prediction)}) {
        v.ctx = other;
        CHECK(x.visit(v, b) == pickup::Visit::Pass);  // the client's own pickup runs as without Kiln
    }
    CHECK(v.receiver_reads == reads && b.counters().filed == 1 && x.stats.refused.load() == 1 && x.stats.foreign.load() == 2);
    // a joined client: no server world
    v.server = 0;
    v.ctx = fw.ctx_client;
    CHECK(x.visit(v, b) == pickup::Visit::Pass && b.counters().filed == 1);
    // the server world's exposure is still pending, refused there
    v.server = fw.server_world();
    v.ctx = fw.ctx_server;
    CHECK(x.visit(v, b) == pickup::Visit::Refuse && b.counters().filed == 1);
}

// Chapter 07 §4.3: "After a Pre allow, a one-shot permit runs the original only for that complete key on the next fresh
// visit. A permit expires at deadline or any metadata mismatch." The helper's real outcome is not seen by the hook: a
// grant takes the drop (the window sample closes the exposure), a failure (no room) leaves it, and the game tries
// again at its next attempt. Where the chapter is silent (that retry) the next attempt is a new decision.
static void test_permit_is_one_shot() {
    World w;
    Broker b;
    pickup::Exposures x;
    DropSampler s{w};
    b.attach(9);
    w.drops[3000] = {2022, 0x2b0cf1d5, 3};
    w.rows[3000] = row_of(3000, 50);
    w.rows[2022] = row_of(2022, 51);
    Visitor v{w, 3000};
    CHECK(x.visit(v, b) == pickup::Visit::Refuse);  // filed at step 10: deadline 12
    auto r = drain(b, 11).at(0);
    answer(b, r, true, 11);
    v.st = 11;
    CHECK(x.visit(v, b) == pickup::Visit::Pass && x.stats.permitted.load() == 1);  // the next fresh visit: the helper runs
    // the helper gave nothing (an inventory without room): the drop is still there, the permit is spent. The game's
    // next attempt is not let through on the old permit; it is a new decision, refused while open
    CHECK(x.visit(v, b) == pickup::Visit::Refuse && b.counters().filed == 2);
    auto r2 = drain(b, 12).at(0);
    CHECK(r2.exposure_epoch > r.exposure_epoch && r2.capture_step == 11);
    // allowed again, and this time the helper gives: the drop goes and the window sample closes the exposure
    answer(b, r2, true, 12);
    v.st = 12;
    CHECK(x.visit(v, b) == pickup::Visit::Pass && x.stats.permitted.load() == 2);
    w.drops.erase(3000);
    x.sample(1, 12, b, s, false);
    CHECK(x.size() == 0 && b.counters().filed == 2);
    // a permit that is not used by its deadline expires: allowed in the Pre of capture + 1, no visit until capture + 3
    w.drops[3000] = {2022, 0x2b0cf1d5, 3};
    v.st = 20;
    CHECK(x.visit(v, b) == pickup::Visit::Refuse && b.counters().filed == 3);
    auto r3 = drain(b, 21).at(0);
    answer(b, r3, true, 21);
    b.window_begin(1, 23);
    x.sample(1, 23, b, s, true);  // window_begin of capture + 3
    v.st = 23;
    CHECK(x.visit(v, b) == pickup::Visit::Refuse && b.counters().filed == 4);  // asked again: no stale permit
    // a timeout (the consumer never answered) lets one attempt through, then asks again: fail open, never a hold for good
    b.window_begin(1, 26);  // capture 23 + 3: TimeoutReleased
    x.sample(1, 26, b, s, true);
    v.st = 26;
    CHECK(x.visit(v, b) == pickup::Visit::Pass && x.stats.released.load() == 1);
    CHECK(x.visit(v, b) == pickup::Visit::Refuse && b.counters().filed == 5);
}

// The walk-over helper's contract per build (pickup_core.h drop_layout): where its receiver and feedback arguments are at
// entry and where it reads the drop's item, from the sigdb captures (events/pickup.*), and which component holds the
// item, from the build's reflection (kiln.types). Server 26430253 / client 26430625: receiver [rsp+0x38], feedback
// [rsp+0x40], keen::ecs::PickupItem at source+8 (itemId +0, pickupAmount u16 +0x1a). Server 27054986: one argument more
// (receiver [rsp+0x40], feedback [rsp+0x48]); DynamicRuntimePickupItem's PickupItemData at source+8 (itemId +0, amount
// +6), and when its itemId is 0 the template's RuntimePickupItem through the fourth argument's slot.
static const pickup::DropCaptures kOldCaptures{0x30, 0x38, 8, 0x1a}, kNewCaptures{0x38, 0x40, 8, 6};

static void drop_layout_per_build() {
    std::string why;
    pickup::DropLayout L;
    fake_pickup_types::g_build = &fake_pickup_types::kOld;
    CHECK(pickup::drop_layout(fake_pickup_types::types(), kOldCaptures, &L, &why));
    CHECK(L.receiver_at == 0x38 && L.feedback_at == 0x40 && L.source_item == 8 && L.item_id == 0 && L.amount == 0x1a &&
          !L.template_fallback && L.component == "PickupItem" && L.template_component.empty());
    // the old build's reflection with the new helper's captures (or the other way round) is no contract Kiln knows
    why.clear();
    CHECK(!pickup::drop_layout(fake_pickup_types::types(), kNewCaptures, &L, &why) && why.find("pickupAmount") != std::string::npos);
    fake_pickup_types::g_build = &fake_pickup_types::kNew;
    why.clear();
    CHECK(pickup::drop_layout(fake_pickup_types::types(), kNewCaptures, &L, &why));
    CHECK(L.receiver_at == 0x40 && L.feedback_at == 0x48 && L.source_item == 8 && L.item_id == 0 && L.amount == 6 &&
          L.template_fallback && L.component == "DynamicRuntimePickupItem" && L.template_component == "RuntimePickupItem" && L.template_size == 8);
    why.clear();
    CHECK(!pickup::drop_layout(fake_pickup_types::types(), kOldCaptures, &L, &why) && !why.empty());
    // captures that are no argument slots or no slice slot
    for (pickup::DropCaptures bad : {pickup::DropCaptures{0x18, 0x40, 8, 6}, pickup::DropCaptures{0x38, 0x38, 8, 6},
                                     pickup::DropCaptures{0x3c, 0x40, 8, 6}, pickup::DropCaptures{0x38, 0x40, 4, 6},
                                     pickup::DropCaptures{0x38, 0x40, 8, -1}, pickup::DropCaptures{-1, 0x40, 8, 6}}) {
        why.clear();
        CHECK(!pickup::drop_layout(fake_pickup_types::types(), bad, &L, &why) && !why.empty());
    }
    why.clear();
    CHECK(!pickup::drop_layout(nullptr, kNewCaptures, &L, &why) && why.find("kiln.types") != std::string::npos);
    fake_pickup_types::g_build = &fake_pickup_types::kOld;
}

// What the hook reads at the helper's entry, as each build's helper reads it (host memory laid out like the game's).
static void hook_reads_per_build() {
    std::string why;
    pickup::DropLayout old_l, new_l;
    fake_pickup_types::g_build = &fake_pickup_types::kOld;
    CHECK(pickup::drop_layout(fake_pickup_types::types(), kOldCaptures, &old_l, &why));
    fake_pickup_types::g_build = &fake_pickup_types::kNew;
    CHECK(pickup::drop_layout(fake_pickup_types::types(), kNewCaptures, &new_l, &why));
    fake_pickup_types::g_build = &fake_pickup_types::kOld;

    // the entry stack: return address, home space, then the stack arguments
    uint8_t stack[0x60] = {};
    const uint32_t r_old = 1001, r_new = 2002;
    std::memcpy(stack + 0x38, &r_old, 4);
    stack[0x40] = 1;  // the old feedback; the new receiver's low byte would be 0xd2
    uint32_t item = 0, amount = 0;
    CHECK(pickup::entry_receiver(old_l, reinterpret_cast<uintptr_t>(stack)) == 1001 && pickup::entry_feedback(old_l, reinterpret_cast<uintptr_t>(stack)) == 1);
    std::memset(stack, 0, sizeof stack);
    std::memcpy(stack + 0x40, &r_new, 4);
    stack[0x48] = 1;
    CHECK(pickup::entry_receiver(new_l, reinterpret_cast<uintptr_t>(stack)) == 2002 && pickup::entry_feedback(new_l, reinterpret_cast<uintptr_t>(stack)) == 1);

    // 26430253: source slice { DynamicIsPlayerInRange*, PickupItem* }; PickupItem 28 bytes, item +0, amount u16 +0x1a
    uint8_t range[16] = {}, pickup_item[28] = {};
    const uint32_t id = 0x2b0cf1d5;
    const uint16_t three = 3;
    std::memcpy(pickup_item, &id, 4);
    std::memcpy(pickup_item + 0x1a, &three, 2);
    const void* old_slice[3] = {range, pickup_item, nullptr};
    CHECK(pickup::hook_item(old_l, reinterpret_cast<uintptr_t>(old_slice), 0, &item, &amount) && item == id && amount == 3);
    // the same bytes read as 27054986's record would be another amount (+6 is inside the ItemReference)
    CHECK(pickup::hook_item(new_l, reinterpret_cast<uintptr_t>(old_slice), 0, &item, &amount) && amount != 3);

    // 27054986: source slice { DynamicIsPlayerInRange*, DynamicRuntimePickupItem* }, template slot in the 4th argument
    uint8_t dyn[8] = {}, tpl[8] = {};
    const uint16_t five = 5, seven = 7;
    std::memcpy(dyn, &id, 4);
    std::memcpy(dyn + 6, &five, 2);
    const uint32_t tpl_id = 0x11223344;
    std::memcpy(tpl, &tpl_id, 4);
    std::memcpy(tpl + 6, &seven, 2);
    const void* tpl_slot[1] = {tpl};
    const void* new_slice[3] = {range, dyn, nullptr};
    CHECK(pickup::hook_item(new_l, reinterpret_cast<uintptr_t>(new_slice), reinterpret_cast<uintptr_t>(tpl_slot), &item, &amount) && item == id &&
          amount == 5);
    // an item id 0 in the drop's own record: the template's record, as the helper takes it
    std::memset(dyn, 0, 4);
    CHECK(pickup::hook_item(new_l, reinterpret_cast<uintptr_t>(new_slice), reinterpret_cast<uintptr_t>(tpl_slot), &item, &amount) &&
          item == tpl_id && amount == 7);
    // no template slot (or an empty one): nothing to say about this visit (the hook passes it)
    CHECK(!pickup::hook_item(new_l, reinterpret_cast<uintptr_t>(new_slice), 0, &item, &amount));
    const void* empty_slot[1] = {nullptr};
    CHECK(!pickup::hook_item(new_l, reinterpret_cast<uintptr_t>(new_slice), reinterpret_cast<uintptr_t>(empty_slot), &item, &amount));
    // the old build has no fallback: item id 0 is read as it is
    std::memset(pickup_item, 0, 4);
    CHECK(pickup::hook_item(old_l, reinterpret_cast<uintptr_t>(old_slice), reinterpret_cast<uintptr_t>(tpl_slot), &item, &amount) && item == 0 &&
          amount == 3);
    const void* no_record[3] = {range, nullptr, nullptr};
    CHECK(!pickup::hook_item(old_l, reinterpret_cast<uintptr_t>(no_record), 0, &item, &amount));
    CHECK(!pickup::hook_item(old_l, 0, 0, &item, &amount));

    // the window samples read the same item from the drop's components: the per-entity record, then the template's
    int tpl_reads = 0;
    auto tpl_of = [&](uint32_t* n) -> const uint8_t* { ++tpl_reads; *n = sizeof tpl; return tpl; };
    std::memcpy(dyn, &id, 4);
    CHECK(pickup::sample_item(new_l, dyn, sizeof dyn, tpl_of, &item, &amount) && item == id && amount == 5 && tpl_reads == 0);
    std::memset(dyn, 0, 4);
    CHECK(pickup::sample_item(new_l, dyn, sizeof dyn, tpl_of, &item, &amount) && item == tpl_id && amount == 7 && tpl_reads == 1);
    auto no_tpl = [](uint32_t* n) -> const uint8_t* { *n = 0; return nullptr; };
    CHECK(!pickup::sample_item(new_l, dyn, sizeof dyn, no_tpl, &item, &amount));
    CHECK(!pickup::sample_item(new_l, dyn, 4, tpl_of, &item, &amount));  // a record too short for the amount
    std::memcpy(pickup_item, &id, 4);
    CHECK(pickup::sample_item(old_l, pickup_item, sizeof pickup_item, tpl_of, &item, &amount) && item == id && amount == 3 && tpl_reads == 1);
    std::memset(pickup_item, 0, 4);
    CHECK(pickup::sample_item(old_l, pickup_item, sizeof pickup_item, tpl_of, &item, &amount) && item == 0 && tpl_reads == 1);
}

// The counts written when a world ends say how often the game's walk-over helper came to a drop anybody listens for:
// none at all means the pickups went another way (the game's auto-collect), not that Kiln let them through.
static void test_summary_has_the_visits() {
    World w;
    Broker b;
    pickup::Exposures x;
    b.attach(9);
    w.drops[3000] = {2022, 0x2b0cf1d5, 3};
    w.rows[3000] = row_of(3000, 50);
    w.rows[2022] = row_of(2022, 51);
    CHECK(pickup::summary(x.stats, 0).find(": visits 0, filed 0 ") != std::string::npos);
    Visitor v{w, 3000};
    for (int i = 0; i < 3; ++i) CHECK(x.visit(v, b) == pickup::Visit::Refuse);
    const std::string text = pickup::summary(x.stats, 5);
    CHECK(text.find(": visits 3, filed 1 (5 on a worker thread), refused visits 3, ") != std::string::npos);
    CHECK(text.find("other worlds' visits passed 0") != std::string::npos);
}

int main() {
    test_summary_has_the_visits();
    drop_layout_per_build();
    hook_reads_per_build();
    test_reset_after_answer_before_next_visit();
    test_request_and_states();
    test_keys_never_cross();
    test_samples_close_exposures();
    test_fail_open();
    test_other_worlds_pass();
    test_permit_is_one_shot();
    std::printf("pickup_test: %d PASS, %d FAIL\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
