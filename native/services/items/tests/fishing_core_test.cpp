// SPDX-License-Identifier: MIT
// Host unit tests for kiln.fishing's portable core (fishing_core.h): runs under ASan/UBSan and TSan.
#include <atomic>
#include <cassert>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <thread>
#include <vector>

#include "../fishing_core.h"

using namespace kitems::fishing_core;

static Guid make_guid(uint8_t tag) {
    Guid g{};
    for (size_t i = 0; i < 16; ++i) g[i] = static_cast<uint8_t>(tag + i);
    return g;
}

static void test_classification() {
    const Guid fish_template{1, 2, 3};
    assert(classify_catch(true, fish_template, "Food_T1_raw_fish_01") == KILN_FISHING_KIND_FISH);
    assert(classify_catch(true, kBootTemplate, "_Material_TX_Damaged_FurBoot_Fishing") == KILN_FISHING_KIND_BOOT);
    assert(classify_catch(true, kBootTemplate, "a_mod_item") == KILN_FISHING_KIND_BOOT);
    assert(classify_catch(true, kTreasureTemplate, "Item_Chest_Junk") == KILN_FISHING_KIND_TREASURE);
    assert(classify_catch(true, fish_template, "Sunken_Treasure_Crate") == KILN_FISHING_KIND_TREASURE);
    assert(classify_catch(false, Guid{}, "Old_Leather_Boot") == KILN_FISHING_KIND_BOOT);
    assert(classify_catch(false, Guid{}, "Consumable_Potion_Health_T7") == KILN_FISHING_KIND_TREASURE);   // a trash table's catch
    assert(classify_catch(false, Guid{}, nullptr) == KILN_FISHING_KIND_OTHER);
}

static void test_registry_factor_and_rules_fast_path() {
    Engine e;
    const Guid fish_g = make_guid(1);
    const Guid boot_g = make_guid(2);
    const Guid spot_g = make_guid(9);

    assert(!e.needs_hook());

    // Registry factor 3.0 on fish_g, default 1.0 on boot_g.
    bool warn = false;
    assert(e.set_registry_factor(fish_g.data(), 3.0f, 10, &warn));
    assert(!warn);
    assert(e.needs_hook());

    float rf = 0;
    uint32_t has = 0;
    assert(e.get_registry_factor(fish_g.data(), &rf, &has) && has == 1 && rf == 3.0f);
    assert(e.get_registry_factor(boot_g.data(), &rf, &has) && has == 0 && rf == 1.0f);

    // Fast path (no subscribers): immediate count = 3 for fish, 1 for boot.
    auto d1 = e.evaluate_catch(101, 5001, KILN_FISHING_KIND_FISH, fish_g, spot_g, 1);
    assert(d1.action == HookAction::Pass && d1.count == 3);
    auto d2 = e.evaluate_catch(101, 5002, KILN_FISHING_KIND_BOOT, boot_g, spot_g, 1);
    assert(d2.action == HookAction::Pass && d2.count == 1);

    // Rule: 3 fish per catch, not for boots and treasure (every do has a get!).
    assert(e.set_registry_factor(fish_g.data(), -1.0f, 10));  // clear registry factor
    assert(!e.needs_hook());

    KilnFishingRule r{};
    r.size = sizeof r;
    r.kind_mask = KILN_FISHING_MASK_FISH;
    r.player = 0;
    r.item_id = 0;
    r.factor = 3.0f;
    r.flat_add = 0;
    r.override_count = -1;
    uint64_t h1 = 0;
    assert(e.set_rule(42, r, &h1, &warn) == KILN_OK && h1 != 0 && !warn);
    assert(e.needs_hook());

    KilnFishingRule got{};
    got.size = sizeof got;
    assert(e.get_rule(h1, &got) == KILN_OK && got.factor == 3.0f && got.kind_mask == KILN_FISHING_MASK_FISH);
    uint32_t n = 0;
    KilnFishingRuleEntry list[4]{};
    assert(e.list_rules(list, 4, &n) == KILN_OK && n == 1 && list[0].handle == h1 && list[0].owner == 42);

    // Fish -> 3, Boot -> 1, Treasure -> 1.
    auto df = e.evaluate_catch(101, 5001, KILN_FISHING_KIND_FISH, fish_g, spot_g, 1);
    assert(df.action == HookAction::Pass && df.count == 3);
    auto db = e.evaluate_catch(101, 5002, KILN_FISHING_KIND_BOOT, boot_g, spot_g, 1);
    assert(db.action == HookAction::Pass && db.count == 1);
    auto dt = e.evaluate_catch(101, 5003, KILN_FISHING_KIND_TREASURE, Guid{}, spot_g, 1);
    assert(dt.action == HookAction::Pass && dt.count == 1);

    // Player-specific rule adds +2 on top of factor (3 + 2 = 5 for player 101, still 3 for player 202).
    KilnFishingRule rp = r;
    rp.player = 101;
    rp.factor = 1.0f;
    rp.flat_add = 2;
    uint64_t h2 = 0;
    assert(e.set_rule(43, rp, &h2) == KILN_OK);
    assert(e.evaluate_catch(101, 5001, KILN_FISHING_KIND_FISH, fish_g, spot_g, 1).count == 5);
    assert(e.evaluate_catch(202, 5001, KILN_FISHING_KIND_FISH, fish_g, spot_g, 1).count == 3);

    // High factor warns once per owner, never refuses!
    KilnFishingRule rbig = r;
    rbig.factor = 250.0f;
    uint64_t hbig = 0;
    assert(e.set_rule(99, rbig, &hbig, &warn) == KILN_OK && warn);
    uint64_t hbig2 = 0;
    assert(e.set_rule(99, rbig, &hbig2, &warn) == KILN_OK && !warn);  // once per owner

    e.clear_owner(99);
    assert(e.remove_rule(h2) == KILN_OK);
    assert(e.remove_rule(h1) == KILN_OK);
    assert(e.remove_rule(h1) == KILN_ERR_NOT_FOUND);
    assert(!e.needs_hook());
}

static void test_cancelable_event_hold_and_verdict() {
    Engine e;
    const Guid fish_g = make_guid(3);
    const Guid spot_g = make_guid(7);

    struct Ctx {
        int calls = 0;
        bool cancel_next = false;
        uint32_t override_to = 0;
        Guid seen_spot{};
    } ctx;

    uint64_t sh = 0;
    auto cb = +[](KilnFishingCatchEvent* ev, void* user) {
        auto* c = static_cast<Ctx*>(user);
        ++c->calls;
        std::memcpy(c->seen_spot.data(), ev->spawn_table_guid, 16);
        if (c->cancel_next) {
            ev->canceled = 1;
        } else if (c->override_to > 0) {
            ev->count = c->override_to;
        }
    };
    assert(e.subscribe_catch(77, cb, &ctx, &sh) == KILN_OK && sh != 0);
    assert(e.needs_hook());

    // Tick N: hook holds catch for 1 tick.
    ctx.override_to = 4;
    auto d_hold = e.evaluate_catch(101, 5001, KILN_FISHING_KIND_FISH, fish_g, spot_g, 1);
    assert(d_hold.action == HookAction::Hold);

    // Tick N+1 Pre: event fires on tick thread.
    assert(e.pump_tick_events() == 1);
    assert(ctx.calls == 1);
    assert(ctx.seen_spot == spot_g);

    // Tick N+1 SimStep: hook consumes verdict (count = 4).
    auto d_pass = e.evaluate_catch(101, 5001, KILN_FISHING_KIND_FISH, fish_g, spot_g, 1);
    assert(d_pass.action == HookAction::Pass && d_pass.count == 4);

    // Cancel flow:
    ctx.cancel_next = true;
    assert(e.evaluate_catch(101, 5002, KILN_FISHING_KIND_BOOT, Guid{}, spot_g, 1).action == HookAction::Hold);
    assert(e.pump_tick_events() == 1);
    auto d_cancel = e.evaluate_catch(101, 5002, KILN_FISHING_KIND_BOOT, Guid{}, spot_g, 1);
    assert(d_cancel.action == HookAction::Cancel && d_cancel.count == 0);

    // Timeout safety: if tick never pumps, release after kHoldTimeoutSteps so player is never stuck!
    ctx.cancel_next = false;
    assert(e.evaluate_catch(303, 5009, KILN_FISHING_KIND_FISH, fish_g, spot_g, 1).action == HookAction::Hold);
    for (uint32_t i = 0; i < kHoldTimeoutSteps - 1; ++i) {
        assert(e.evaluate_catch(303, 5009, KILN_FISHING_KIND_FISH, fish_g, spot_g, 1).action == HookAction::Hold);
    }
    auto d_to = e.evaluate_catch(303, 5009, KILN_FISHING_KIND_FISH, fish_g, spot_g, 1);
    assert(d_to.action == HookAction::Pass && d_to.count == 1);
    assert(e.metrics().held_timeouts == 1);

    assert(e.unsubscribe_catch(sh) == KILN_OK);
    assert(!e.needs_hook());
}

// A player who logs out (or leaves the state) in the one held step never collects the verdict. It must not wait for that
// player's next catch of the same item, and must not fill the queue until no event is raised at all.
static void test_uncollected_verdict_is_dropped() {
    Engine e;
    const Guid fish_g = make_guid(3), spot_g = make_guid(7);
    int calls = 0;
    uint64_t sh = 0;
    auto cb = +[](KilnFishingCatchEvent* ev, void* user) {
        ++*static_cast<int*>(user);
        ev->canceled = 1;
    };
    assert(e.subscribe_catch(77, cb, &calls, &sh) == KILN_OK);
    for (KilnEntity p = 1; p <= 256; ++p)
        assert(e.evaluate_catch(p, 5001, KILN_FISHING_KIND_FISH, fish_g, spot_g, 1).action == HookAction::Hold);
    for (int i = 0; i < 200; ++i) e.pump_tick_events();
    assert(calls == 256);
    // the queue has room again, and the same player's next catch asks the handlers again instead of using the old answer
    assert(e.evaluate_catch(9999, 5001, KILN_FISHING_KIND_FISH, fish_g, spot_g, 1).action == HookAction::Hold);
    assert(e.evaluate_catch(1, 5001, KILN_FISHING_KIND_FISH, fish_g, spot_g, 1).action == HookAction::Hold);
    e.pump_tick_events();
    assert(calls == 258);
    // a verdict that is collected a few steps late (a busy server) is still the one that was given
    for (int i = 0; i < 5; ++i) e.pump_tick_events();
    assert(e.evaluate_catch(1, 5001, KILN_FISHING_KIND_FISH, fish_g, spot_g, 1).action == HookAction::Cancel);
}

// A handler that takes another one away (a mod unloading another) in the middle of the dispatch: that one is not called.
static void test_unsubscribed_during_dispatch() {
    static Engine* engine = nullptr;
    static uint64_t second = 0;
    static int second_calls = 0;
    Engine e;
    engine = &e;
    uint64_t first = 0;
    assert(e.subscribe_catch(1, +[](KilnFishingCatchEvent* ev, void*) { ev->count = 3; engine->clear_owner(2); }, nullptr, &first) == KILN_OK);
    assert(e.subscribe_catch(2, +[](KilnFishingCatchEvent* ev, void*) { ev->count = 9; ++second_calls; }, nullptr, &second) == KILN_OK);
    assert(e.evaluate_catch(1, 5001, KILN_FISHING_KIND_FISH, Guid{}, Guid{}, 1).action == HookAction::Hold);
    e.pump_tick_events();
    const auto d = e.evaluate_catch(1, 5001, KILN_FISHING_KIND_FISH, Guid{}, Guid{}, 1);
    assert(second_calls == 0 && d.action == HookAction::Pass && d.count == 3);
}

static void test_concurrent_workers_and_tick() {
    Engine e;
    const Guid fish_g = make_guid(11);
    const Guid spot_g = make_guid(12);
    std::atomic<int> seen{0};
    uint64_t sh = 0;
    auto cb = +[](KilnFishingCatchEvent* ev, void* user) {
        auto* cnt = static_cast<std::atomic<int>*>(user);
        cnt->fetch_add(1, std::memory_order_relaxed);
        if (ev->catch_kind == KILN_FISHING_KIND_FISH) ev->count = 3;
    };
    assert(e.subscribe_catch(1, cb, &seen, &sh) == KILN_OK);

    std::atomic<bool> stop{false};
    std::thread tick([&] {
        while (!stop.load(std::memory_order_acquire)) {
            e.pump_tick_events();
            std::this_thread::sleep_for(std::chrono::microseconds(50));
        }
        e.pump_tick_events();
    });

    std::vector<std::thread> workers;
    for (int t = 0; t < 4; ++t) {
        workers.emplace_back([&, t] {
            for (int i = 0; i < 40; ++i) {
                const KilnEntity p = static_cast<KilnEntity>(1000 + t * 100 + i);
                HookDecision d{};
                for (int tries = 0; tries < 200; ++tries) {
                    d = e.evaluate_catch(p, 7001, KILN_FISHING_KIND_FISH, fish_g, spot_g, 1);
                    if (d.action != HookAction::Hold) break;
                    std::this_thread::yield();
                }
                assert(d.action == HookAction::Pass);
                assert(d.count == 3 || d.count == 1);
            }
        });
    }
    for (auto& w : workers) w.join();
    stop.store(true, std::memory_order_release);
    tick.join();
    assert(e.metrics().catches_seen == 160);
    assert(e.unsubscribe_catch(sh) == KILN_OK);
}

int main() {
    test_classification();
    test_registry_factor_and_rules_fast_path();
    test_cancelable_event_hold_and_verdict();
    test_uncollected_verdict_is_dropped();
    test_unsubscribed_during_dispatch();
    test_concurrent_workers_and_tick();
    std::printf("fishing_core_test: all checks passed\n");
    return 0;
}
