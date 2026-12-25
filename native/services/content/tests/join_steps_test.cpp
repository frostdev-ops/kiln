// SPDX-License-Identifier: MIT
// kiln.content, host test: entering a joined world must not hold the game's main thread for seconds in one Kiln step
// (report KR-ZK2Q: one Pre of 2,233 ms; the game reads no message meanwhile and its 1 MiB store overflows). content.cpp's
// real pre() over packreload_test.cpp's fake game, with a made-up clock: the cases count parts per step, never time.
//  - a joined player's (CLIENT) world: the ready check and the packs in one step, then one heavy content-ready callback per
//    step; "ready" (status, every table call) is true inside the callbacks and, for everyone else, only after the last one
//  - cheap callbacks keep to the first step: a small mod list starts no slower
//  - a SERVER world (a dedicated server and a hosted world) is never spread: the docs promise that OnReady and the data
//    packs are done before the game reads the save and before anybody joins, and items hang on it (Content.cs, content.md,
//    gamedata.md)
//  - a world that stops between two steps gets nothing more; the next one calls every callback once again
//  - a subscriber gone (unsubscribed, or its owner revoked) between two steps is not called
#define KILN_JOIN_STEPS_TEST
#include "packreload_test.cpp"

#include <thread>

// on_world_event's route to the live fog (fog_live.cpp), which these cases' world stops do not look at
namespace kc {
void fog_client_event(uint32_t, uint32_t) {}
}  // namespace kc

namespace {

int64_t g_us = 0;                   // the made-up clock of a step's parts
constexpr int64_t kHeavyUs = 150'000, kLightUs = 2'000;
uint32_t g_pres = 0;                // pre() calls of the current case
uint32_t g_case_kind = KILN_WORLD_CLIENT;
int64_t g_build_us = 1'400'000;     // the ready check of a big mod list
int64_t test_now() { return g_us; }

// ---- what the callbacks see ----
struct Call {
    uint32_t step;
    std::string who;
    uint64_t generation;
    uint32_t reason;
    bool ready;      // t_status inside the callback
    uint32_t count;  // t_count inside the callback (a table call)
    bool worker;     // both, asked by a thread the callback started and waited for
};
std::vector<Call> g_calls;

bool status_ready() {
    KilnContentStatus s{};
    s.size = sizeof s;
    t_status(&s);
    return s.ready != 0;
}
// What a thread other than the world's sees: the registries (ready, and a table call answered) or nothing.
bool worker_sees_them() {
    bool sees = false;
    std::thread([&] { sees = status_ready() && t_count(KILN_CONTENT_ITEMS) == 1; }).join();
    return sees;
}
struct Sub {
    const char* name;
    int64_t cost;
    KilnOwner owner = 0;
    KilnHandle handle = 0;
};
void KILN_CALL on_ready_cb(uint64_t generation, uint32_t reason, void* user) {
    auto* s = static_cast<Sub*>(user);
    g_calls.push_back({g_pres, s->name, generation, reason, status_ready(), t_count(KILN_CONTENT_ITEMS), worker_sees_them()});
    g_us += s->cost;
}

KilnOwner g_revoked = 0;
KilnResult KILN_CALL post_world_revoking(KilnOwner o, uint32_t, KilnTaskFn, void*) { return o == g_revoked ? KILN_ERR_REVOKED : KILN_OK; }
uintptr_t KILN_CALL singleton(uintptr_t, KilnStr name) {
    return std::string(name.ptr, name.len) == "g38_items::ItemRegistry" ? 0x7000 : 0;
}

void items_registry() {
    g_us += g_build_us;
    Registry& items = reg(KILN_CONTENT_ITEMS);
    items.entries.clear(), items.by_id.clear(), items.by_name.clear(), items.by_lower.clear(), items.by_addr.clear();
    items.schema.fields.clear();
    items.kind = KILN_CONTENT_ITEMS;
    items.label = "items";
    items.available = true;
    Entry e;
    e.name = "Wood", e.id = fnv1a(e.name), e.addr = kWood;
    items.add(e);
}

void one_step() {
    ++g_pres;
    KilnTickInfo t{};
    t.size = sizeof t;
    t.step = 1000 + 4ull * g_pres;  // every step may try the ready check; never an owner probe's or a timing line's
    if (t.step % 25 == 0 || t.step % 250 == 0) t.step += 4;
    pre(&t, g_case_kind, 0x5000);
    pack_scan_wait();
}
// Steps until the registries are built (the step that built them is the last one made).
void until_built() {
    const size_t before = count_logged("registries ready at step");
    for (int i = 0; i < 20 && count_logged("registries ready at step") == before; ++i) one_step();
    check(count_logged("registries ready at step") == before + 1, "the ready check built the registries");
}

void reset_case(uint32_t kind, std::vector<Sub>& subs) {
    if (g_world.load() || g_ready.load()) {
        KilnWorldEvent ev{sizeof ev, KILN_WORLD_STOPPING, g_kind.load(), 1, 0x5000};
        on_world_event(&ev, nullptr);
    }
    {
        std::lock_guard lock(g_sub_mu);
        g_subs.clear();
    }
    g_calls.clear();
    g_pres = 0, g_us = 0, g_revoked = 0, g_case_kind = kind;
    g_last_item_count = 0, g_stable = 0, g_first_step = 0;
    for (Sub& s : subs) t_subscribe_ready(s.owner, &on_ready_cb, &s, &s.handle);
}
std::string order() {
    std::string s;
    for (const Call& c : g_calls) s += c.who + "@" + std::to_string(c.step) + " ";
    return s;
}

void joined_world_spreads() {
    std::printf("joined world: one heavy part per step\n");
    std::vector<Sub> subs{{"a", kHeavyUs}, {"b", kHeavyUs}, {"c", kHeavyUs}};
    reset_case(KILN_WORLD_CLIENT, subs);
    until_built();
    const uint32_t built = g_pres;
    check(g_calls.empty(), "the step of the ready check calls no callback: " + order());
    check(!status_ready() && t_count(KILN_CONTENT_ITEMS) == 0, "not ready for anyone before the callbacks ran");
    for (int i = 0; i < 6; ++i) {
        const size_t before = g_calls.size();
        one_step();
        check(g_calls.size() - before <= 1, "at most one heavy callback in a step");
        if (g_calls.size() < 3) check(!status_ready() && !worker_sees_them(), "not ready between two callbacks, on any thread");
    }
    check(g_calls.size() == 3 && g_calls[0].who == "a" && g_calls[1].who == "b" && g_calls[2].who == "c" &&
              g_calls[0].step > built && g_calls[1].step == g_calls[0].step + 1 && g_calls[2].step == g_calls[1].step + 1,
          "each in its own step, in subscription order: " + order());
    for (const Call& c : g_calls) {
        check(c.ready && c.count == 1, "the callback sees the registries as ready (" + c.who + ")");
        check(c.worker, "and so does a thread it waits for (" + c.who + ")");
    }
    check(status_ready() && t_count(KILN_CONTENT_ITEMS) == 1, "ready for everyone after the last one");
}

void cheap_callbacks_start_as_before() {
    std::printf("joined world: cheap parts stay in one step\n");
    g_build_us = 30'000;
    std::vector<Sub> subs{{"a", kLightUs}, {"b", kLightUs}};
    reset_case(KILN_WORLD_CLIENT, subs);
    until_built();
    check(g_calls.size() == 2 && g_calls[0].step == g_pres && g_calls[1].step == g_pres, "both in the step of the ready check: " + order());
    check(status_ready(), "and ready at once");
    g_build_us = 1'400'000;
}

void server_world_is_never_spread() {
    std::printf("server world (dedicated and hosted): everything in the first step\n");
    std::vector<Sub> subs{{"a", kHeavyUs}, {"b", kHeavyUs}, {"c", kHeavyUs}};
    reset_case(KILN_WORLD_SERVER, subs);
    until_built();
    check(g_calls.size() == 3 && g_calls[0].step == g_pres && g_calls[2].step == g_pres,
          "every callback in the step that built the registries, before the game reads the save: " + order());
    check(status_ready(), "ready in that step");
}

// The promise does not hang on which world ticked first: a server world is never spread. Had a hosted start ever built from its client
// world first (the game has not been seen to), that round would be dropped and the server world would call everything in its own step.
void server_world_after_a_client_one() {
    std::printf("a server world after a client world's round: everything in its own first step\n");
    std::vector<Sub> subs{{"a", kHeavyUs}, {"b", kHeavyUs}, {"c", kHeavyUs}};
    reset_case(KILN_WORLD_CLIENT, subs);
    until_built();
    one_step();
    check(g_calls.size() == 1, "one callback ran for the client world: " + order());
    g_case_kind = KILN_WORLD_SERVER;
    g_last_item_count = 0, g_stable = 0;
    until_built();
    std::string names;
    bool in_one = g_calls.size() == 4;
    for (size_t i = 1; i < g_calls.size(); ++i) names += g_calls[i].who, in_one = in_one && g_calls[i].step == g_pres;
    check(names == "abc" && in_one, "every callback in the step that built the server world's registries: " + order());
    check(status_ready(), "ready in that step");
}

void world_stops_between_steps() {
    std::printf("joined world: it stops between two callbacks\n");
    std::vector<Sub> subs{{"a", kHeavyUs}, {"b", kHeavyUs}, {"c", kHeavyUs}};
    reset_case(KILN_WORLD_CLIENT, subs);
    until_built();
    one_step();
    check(g_calls.size() == 1, "one callback ran: " + order());
    KilnWorldEvent ev{sizeof ev, KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 1, 0x5000};
    on_world_event(&ev, nullptr);
    check(!status_ready() && g_world.load() == 0, "the world is gone");
    // no step of the ended world calls anything: the next world's ready check comes first
    g_last_item_count = 0, g_stable = 0;
    const size_t after_stop = g_calls.size();
    one_step();
    check(g_calls.size() == after_stop, "nothing runs into the ended world: " + order());
    until_built();
    for (int i = 0; i < 6; ++i) one_step();
    std::string names;
    for (size_t i = after_stop; i < g_calls.size(); ++i) names += g_calls[i].who;
    check(names == "abc", "the next world calls every one once again, from the first: " + names);
}

void gone_between_steps() {
    std::printf("joined world: a subscriber goes between two steps\n");
    std::vector<Sub> subs{{"a", kHeavyUs}, {"b", kHeavyUs, 77}, {"c", kHeavyUs}, {"d", kHeavyUs}};
    reset_case(KILN_WORLD_CLIENT, subs);
    until_built();
    one_step();
    g_revoked = 77;                                // b's mod unloaded (its code is gone)
    t_unsubscribe_ready(subs[2].handle);           // c took itself off
    for (int i = 0; i < 6; ++i) one_step();
    std::string names;
    for (const Call& c : g_calls) names += c.who;
    check(names == "ad", "only the ones still there are called: " + names);
    check(status_ready(), "and the world is ready after the last of them");
}

// A subscriber with several parts of its own (Kiln.Content's handlers): it holds its turn after each but the last.
struct Parts {
    int left = 0, done = 0;
    std::vector<std::string> seen;  // "<generation>:<goes on>"
};
void KILN_CALL many_parts(uint64_t generation, uint32_t, void* user) {
    auto* p = static_cast<Parts*>(user);
    if (!kReadyStep.continuing()) p->done = 0;
    p->seen.push_back(std::to_string(generation) + (kReadyStep.continuing() ? "+" : ""));
    g_calls.push_back({g_pres, "parts", generation, 0, status_ready(), 0, false});
    g_us += kHeavyUs;
    if (++p->done < p->left) {
        check(kReadyStep.out_of_time() != 0 && kReadyStep.spreading() != 0, "a heavy part used the step's time");
        kReadyStep.hold();
    }
}

void a_callback_holds_its_turn() {
    std::printf("joined world: a callback goes on over several steps\n");
    std::vector<Sub> subs{{"b", kHeavyUs}};
    Parts parts{3};
    reset_case(KILN_WORLD_CLIENT, subs);
    {
        std::lock_guard lock(g_sub_mu);
        g_subs.clear();
    }
    KilnHandle h = 0;
    t_subscribe_ready(0, &many_parts, &parts, &h);
    t_subscribe_ready(0, &on_ready_cb, &subs[0], &subs[0].handle);
    until_built();
    const uint64_t first = generation();
    one_step();
    // the packs apply again between two of its parts (Content.ReloadPacks from a handler): the round finishes, then they run once more
    apply_packs(true);
    for (int i = 0; i < 10; ++i) {
        const size_t before = g_calls.size();
        one_step();
        check(g_calls.size() - before <= 1, "one part in a step");
    }
    std::string got;
    for (const std::string& x : parts.seen) got += x + " ";
    const std::string g1 = std::to_string(first), g2 = std::to_string(first + 1);
    check(got == g1 + " " + g1 + "+ " + g1 + "+ " + g2 + " " + g2 + "+ " + g2 + "+ ", "each part once per generation, the first round first: " + got);
    // b had not run yet: one call, with the newest generation (a pending flag holds no history)
    check(g_calls.size() == 7 && g_calls[6].who == "b" && g_calls[6].generation == first + 1, "the other subscriber after it, once: " + order());
    check(status_ready() && !kReadyStep.spreading() && !kReadyStep.continuing() && !kReadyStep.out_of_time(), "ready, no round left");
}

}  // namespace

int main() {
    setup();
    fake::api.singleton = &singleton;
    fake::api.post_world = &post_world_revoking;
    fake::map_entries = 1;
    fake::registries_build = &items_registry;
    g_step_now_us = &test_now;
    E.reflection = true;
    E.recipes = false;
    E.items_loading = 0x10, E.items_started = 0x11, E.items_map = 0x20;
    fake::mem[0x7000 + 0x10] = 0, fake::mem[0x7000 + 0x11] = 1;
    fake::write32(kWood, 10);
    joined_world_spreads();
    cheap_callbacks_start_as_before();
    server_world_is_never_spread();
    server_world_after_a_client_one();
    world_stops_between_steps();
    gone_between_steps();
    a_callback_holds_its_turn();
    if (failures) std::printf("join-steps-test: %d check(s) FAILED\n", failures);
    else std::printf("join-steps-test: all checks passed\n");
    return failures ? 1 : 0;
}
