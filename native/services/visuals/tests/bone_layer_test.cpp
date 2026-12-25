// SPDX-License-Identifier: MIT
// Host unit tests for bone_layer_core.h over made-up game memory: which evaluation the layer acts in, what it never
// touches, how clips and turns by code lie over the game's pose, the matrices and pose store walks, and the published
// table under a writer (--threads-only, built with ThreadSanitizer).
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <memory>
#include <string>
#include <thread>
#include <vector>

#include "bone_layer_core.h"
#include "bone_test_skeleton.h"

namespace {

int g_fail = 0;
void check(bool ok, const char* msg) {
    if (!ok) {
        std::fprintf(stderr, "FAIL: %s\n", msg);
        ++g_fail;
    }
}
bool near(float a, float b, float eps = 1e-4f) { return std::fabs(a - b) <= eps; }
// The same turn (q and -q are one).
bool same_turn(const kbc::Quat& a, const kbc::Quat& b, float eps = 1e-4f) {
    const float s = a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w < 0 ? -1.f : 1.f;
    return near(a.x, b.x * s, eps) && near(a.y, b.y * s, eps) && near(a.z, b.z * s, eps) && near(a.w, b.w * s, eps);
}

// ---- made-up game memory: offsets of the test's own, not the game's ----
const kbl::Layout kAt{24, 32, 16, 8, 8, 16, 100, 101};

template <class T>
void write(uint8_t* at, T v) {
    std::memcpy(at, &v, sizeof v);
}

struct Game {
    skel::Body rest;
    std::vector<uint8_t> instance = std::vector<uint8_t>(128);
    alignas(8) uint8_t stack[64] = {};
    std::vector<uint8_t> hierarchy = std::vector<uint8_t>(64 + sizeof(uint16_t) * kbl::kJoints);
    static constexpr size_t kBytes = size_t{kbl::kJoints} * 3 * 16, kFrame = kBytes + 64;
    std::vector<float> buffer = std::vector<float>(2 * kFrame / sizeof(float));

    Game() {
        write<const uint8_t*>(stack, hierarchy.data());
        write<uint8_t*>(stack + kAt.stack_buffer, reinterpret_cast<uint8_t*>(buffer.data()));
        write<uint64_t>(stack + kAt.stack_frame, kFrame);
        write<uint64_t>(stack + kAt.stack_depth, 2);
        write<uint64_t>(stack + kAt.stack_joints, kbl::kJoints);
        write<uint32_t>(hierarchy.data() + kAt.hierarchy_count, kbl::kJoints);
        write<int32_t>(hierarchy.data() + kAt.hierarchy_parents, 64 - static_cast<int32_t>(kAt.hierarchy_parents));
        std::memcpy(hierarchy.data() + 64, rest.parents, sizeof rest.parents);
        fill();
    }
    uint8_t* top() { return reinterpret_cast<uint8_t*>(buffer.data()) + kFrame; }
    void fill() {
        std::memcpy(top(), rest.turns, sizeof rest.turns);
        std::memcpy(top() + sizeof rest.turns, rest.places, sizeof rest.places);
        std::memcpy(top() + 2 * sizeof rest.turns, rest.sizes, sizeof rest.sizes);
    }
    bool untouched() {
        return !std::memcmp(top(), rest.turns, sizeof rest.turns) &&
               !std::memcmp(top() + sizeof rest.turns, rest.places, sizeof rest.places) &&
               !std::memcmp(top() + 2 * sizeof rest.turns, rest.sizes, sizeof rest.sizes);
    }
    skel::Body now() {
        skel::Body b = rest;
        std::memcpy(b.turns, top(), sizeof b.turns);
        std::memcpy(b.places, top() + sizeof b.turns, sizeof b.places);
        std::memcpy(b.sizes, top() + 2 * sizeof b.turns, sizeof b.sizes);
        return b;
    }
    kbl::Posed pose(const kbl::Published<kbl::Layer>& table, uint8_t pass) {
        return kbl::on_pose(instance.data(), stack, pass, table, kAt);
    }
    uintptr_t key() const { return reinterpret_cast<uintptr_t>(instance.data()); }
};

kbc::Quat turn_at(const skel::Body& b, uint32_t j) {
    return {b.turns[j * 4], b.turns[j * 4 + 1], b.turns[j * 4 + 2], b.turns[j * 4 + 3]};
}
// A bone's turn in the character's frame.
kbc::Quat model_turn(const skel::Body& b, uint32_t j) {
    kbc::Quat q = turn_at(b, j);
    for (uint32_t p = b.parents[j]; p < j; j = p, p = b.parents[j]) q = kbc::mul(turn_at(b, p), q);
    return q;
}

KilnBoneTurnRow turn_row(uint16_t joint, const kbc::Quat& q, int32_t order = 0, bool replaces = false, float weight = 1) {
    KilnBoneTurnRow r{};
    r.joint = joint;
    r.flags = static_cast<uint16_t>(KILN_BONE_TURN | (replaces ? KILN_BONE_REPLACES : 0));
    r.order = order;
    r.weight = weight;
    r.turn[0] = q.x, r.turn[1] = q.y, r.turn[2] = q.z, r.turn[3] = q.w;
    return r;
}

// A clip of one frame as the cook writes it: each track turns a bone to `turn`; `keeps` keep their direction.
struct Track {
    uint16_t joint;
    kbc::Quat turn;
    float weight = 1;
};
std::shared_ptr<const kbc::Clip> clip_of(const std::vector<Track>& tracks, const std::vector<uint16_t>& keeps = {}) {
    std::vector<uint8_t> v{'K', 'B', 'C', '1'};
    auto put16 = [&](uint16_t x) { v.push_back(x & 0xff), v.push_back(x >> 8); };
    auto put32 = [&](uint32_t x) { put16(x & 0xffff), put16(x >> 16); };
    auto putf = [&](float f) {
        uint32_t u;
        std::memcpy(&u, &f, 4);
        put32(u);
    };
    put16(1), put16(30), put16(1), put16(static_cast<uint16_t>(tracks.size())), put16(static_cast<uint16_t>(keeps.size()));
    put16(kbc::kMovesPlayerBones), putf(0);
    v.resize(v.size() + 16);
    const uint32_t first = static_cast<uint32_t>((36 + tracks.size() * 12 + keeps.size() * 2 + 3) & ~size_t{3});
    for (size_t i = 0; i < tracks.size(); ++i) {
        put16(tracks[i].joint), v.push_back(kbc::kTurn), v.push_back(0), putf(tracks[i].weight);
        put32(first + static_cast<uint32_t>(i) * 8);
    }
    for (uint16_t k : keeps) put16(k);
    v.resize(first);
    for (const Track& t : tracks)
        for (float c : {t.turn.x, t.turn.y, t.turn.z, t.turn.w})
            put16(static_cast<uint16_t>(static_cast<int16_t>(std::lround(c * 32767))));
    auto clip = std::make_shared<kbc::Clip>();
    const char* why = "";
    check(kbc::Clip::parse(v.data(), v.size(), *clip, &why), why);
    return clip;
}

KilnBoneClipRow clip_row(uint32_t id, float weight = 1, int32_t order = 0) {
    KilnBoneClipRow r{};
    r.clip = id;
    r.order = order;
    r.weight = weight;
    r.speed = 1;
    r.place = NAN;
    r.start_ms = 1000;
    return r;
}

std::shared_ptr<const kbl::Layer> layer_of(const std::vector<KilnBoneTurnRow>& turns, const kbl::Clips& clips = {},
                                           const std::vector<KilnBoneClipRow>& playing = {}, int64_t now = 5000) {
    auto layer = std::make_shared<kbl::Layer>();
    kbl::build_layer(clips, playing, turns, now, *layer);
    return layer;
}

void publish(kbl::Published<kbl::Layer>& table, uintptr_t key, std::shared_ptr<const kbl::Layer> layer) {
    table.publish({{key, std::move(layer)}});
}

const kbc::Quat kBent = skel::about(0, 0, 1, 90);

void the_last_evaluation_only() {
    Game g;
    kbl::Published<kbl::Layer> table;
    publish(table, g.key(), layer_of({turn_row(10, kBent)}));
    const kbc::Quat rest = turn_at(g.rest, 10), bent = kbc::mul(rest, kBent);

    check(g.pose(table, 1) == kbl::Posed::NotThisPass && g.untouched(), "one evaluation a frame: not the second run");
    check(g.pose(table, 0) == kbl::Posed::Applied && same_turn(turn_at(g.now(), 10), bent), "one evaluation a frame: the first");
    check(g.instance[kAt.force] == 0, "one evaluation a frame: nothing forced");

    // a graph with a second root: the second run starts from the first one's pose, so only it acts
    g.fill();
    g.instance[kAt.two_pass] = 1;
    check(g.pose(table, 0) == kbl::Posed::NotThisPass && g.untouched(), "two evaluations: not in the first");
    check(g.instance[kAt.force] == 1, "two evaluations: the second is made to run");
    check(g.pose(table, 1) == kbl::Posed::Applied, "two evaluations: in the second");
    check(same_turn(turn_at(g.now(), 10), bent), "two evaluations: applied once");
}

void what_it_never_touches() {
    Game g;
    kbl::Published<kbl::Layer> table;
    check(g.pose(table, 0) == kbl::Posed::NotOurs && g.untouched(), "an empty table");
    Game other;
    publish(table, other.key(), layer_of({turn_row(10, kBent)}));
    const std::vector<uint8_t> instance = g.instance;
    check(g.pose(table, 0) == kbl::Posed::NotOurs && g.untouched() && g.instance == instance, "another instance");

    publish(table, g.key(), layer_of({turn_row(10, kBent)}));
    write<uint64_t>(g.stack + kAt.stack_depth, 0);
    check(g.pose(table, 0) == kbl::Posed::NotThisPose && g.untouched(), "nothing on the stack");
    write<uint64_t>(g.stack + kAt.stack_depth, 2);
    write<uint64_t>(g.stack + kAt.stack_joints, kbl::kJoints - 1);
    check(g.pose(table, 0) == kbl::Posed::NotThisPose && g.untouched(), "a pose of another joint count");
    write<uint64_t>(g.stack + kAt.stack_joints, kbl::kJoints);
    write<uint32_t>(g.hierarchy.data() + kAt.hierarchy_count, 150);
    check(g.pose(table, 0) == kbl::Posed::NotThisPose && g.untouched(), "a skeleton of another joint count");
    write<uint32_t>(g.hierarchy.data() + kAt.hierarchy_count, kbl::kJoints);
    check(kbl::on_pose(g.instance.data(), nullptr, 0, table, kAt) == kbl::Posed::NotThisPose, "no stack");
    check(g.pose(table, 0) == kbl::Posed::Applied, "and then it is ours again");
}

void weights_and_fades() {
    const kbl::Clips clips{{7, clip_of({{5, kBent}})}};
    for (float w : {0.f, 0.5f, 1.f}) {
        Game g;
        kbl::Published<kbl::Layer> table;
        publish(table, g.key(), layer_of({}, clips, {clip_row(7, w)}));
        g.pose(table, 0);
        const kbc::Quat want = skel::about(0, 0, 1, 90 * w);
        if (w == 0) check(g.untouched(), "weight 0: the game's pose, bit for bit");
        else check(same_turn(turn_at(g.now(), 5), want, 1e-3f), "weight 0.5 and 1");
    }
    KilnBoneClipRow in = clip_row(7);
    in.start_ms = 4900, in.fade_in = 0.2f;
    check(near(layer_of({}, clips, {in})->ops.at(0).weight, 0.5f), "half way through the fade in");
    KilnBoneClipRow out = clip_row(7);
    out.end_ms = 4900, out.fade_out = 0.2f;
    check(near(layer_of({}, clips, {out})->ops.at(0).weight, 0.5f), "half way through the fade out");
    out.end_ms = 4000;
    check(layer_of({}, clips, {out})->empty(), "faded out: nothing left");
    check(layer_of({}, {}, {clip_row(7)})->empty(), "a clip that isn't known does nothing");
}

void direction_is_kept() {
    // the clip turns the hips 90 degrees to the side; the spine keeps the direction the game gave it (the aim)
    const kbl::Clips clips{{7, clip_of({{1, skel::about(0, 1, 0, 90)}}, {10})}};
    Game g;
    g.rest.turn(12, skel::about(1, 0, 0, 25));
    g.fill();
    kbl::Published<kbl::Layer> table;
    publish(table, g.key(), layer_of({}, clips, {clip_row(7)}));
    g.pose(table, 0);
    const skel::Body now = g.now();
    check(same_turn(model_turn(now, 1), skel::about(0, 1, 0, 90), 1e-4f), "the hips turned");
    check(!same_turn(model_turn(now, 2), model_turn(g.rest, 2), 1e-2f), "the leg went with them");
    for (uint32_t j : {10u, 12u, 15u, 17u, 44u})
        check(same_turn(model_turn(now, j), model_turn(g.rest, j), 1e-4f), "the spine and all above keep their direction");
}

void two_mods_on_one_bone() {
    const kbc::Quat a = skel::about(0, 0, 1, 30), b = skel::about(1, 0, 0, 60);
    const kbl::Clips clips{{1, clip_of({{5, a}})}, {2, clip_of({{5, b}})}};
    auto posed = [&](int32_t order_a, int32_t order_b, float weight) {
        Game g;
        kbl::Published<kbl::Layer> table;
        publish(table, g.key(), layer_of({}, clips, {clip_row(1, weight, order_a), clip_row(2, weight, order_b)}));
        g.pose(table, 0);
        return turn_at(g.now(), 5);
    };
    check(same_turn(posed(1, 2, 1), b, 1e-3f) && same_turn(posed(2, 1, 1), a, 1e-3f), "at full weight the later clip is seen");
    const kbc::Quat rest{};
    check(same_turn(posed(1, 2, 0.5f), kbc::nlerp(kbc::nlerp(rest, a, 0.5f), b, 0.5f), 1e-3f), "clips blend in their order");
    check(!same_turn(posed(1, 2, 0.5f), posed(2, 1, 0.5f), 1e-3f), "the order shows");

    // code after the clips: added in the bone's own frame, or in the game's stead, in its own order
    auto coded = [&](const std::vector<KilnBoneTurnRow>& rows) {
        Game g;
        kbl::Published<kbl::Layer> table;
        publish(table, g.key(), layer_of(rows, clips, {clip_row(1)}));
        g.pose(table, 0);
        return turn_at(g.now(), 5);
    };
    check(same_turn(coded({turn_row(5, b)}), kbc::mul(a, b), 1e-3f), "a turn by code is added after the clip");
    check(same_turn(coded({turn_row(5, b, 2, true), turn_row(5, a, 1)}), b, 1e-3f), "a later replace wins");
    check(same_turn(coded({turn_row(5, b, 1, true), turn_row(5, a, 2)}), kbc::mul(b, a), 1e-3f), "a later turn adds to it");
    KilnBoneTurnRow own = turn_row(5, b);
    own.set = 9;
    check(same_turn(coded({own}), a, 1e-3f), "rows of a mod's own bone set are not these");
    KilnBoneTurnRow far = turn_row(5, b);
    check(kbl::usable(far), "a turn");
    far.offset[1] = 1e30f;
    check(!kbl::usable(far), "a number no body has is refused, or the character would be drawn at the end of the world");
    check(layer_of({turn_row(102, b)})->empty(), "a joint after the player's is not one of these");
}

// A fault while the game's memory is touched must not leave the table held: the next publish would never return.
void a_fault_leaves_the_table_free() {
    Game g;
    kbl::Published<kbl::Layer> table;
    publish(table, g.key(), layer_of({turn_row(10, kBent)}));
    const kbl::Run faulting = [](void (*)(void*), void*) { return false; };
    check(kbl::on_pose(g.instance.data(), g.stack, 0, table, kAt, faulting) == kbl::Posed::Faulted, "a fault is told");
    publish(table, g.key(), layer_of({turn_row(10, kBent)}));
    publish(table, g.key(), layer_of({turn_row(10, kBent)}));
    check(g.pose(table, 0) == kbl::Posed::Applied, "and the table goes on");
}

void matrices_by_their_locals() {
    skel::Body b;
    auto m = skel::matrices(b);
    const auto was = m;
    float locals[12] = {};
    void* out_span[2] = {m.data(), nullptr};
    void* in_span[2] = {locals, nullptr};
    std::vector<uint8_t> hierarchy(64);
    write<uint32_t>(hierarchy.data() + kAt.hierarchy_count, kbl::kJoints);
    auto thick = std::make_shared<kbl::Thickness>();
    kbl::Sizes s;
    s.set(40, 1, 2);
    kbl::thickness_of(s, kbl::kJoints, nullptr, *thick);
    kbl::Published<kbl::Thickness> table;
    check(kbl::on_matrices(out_span, in_span, hierarchy.data(), table, kAt) == kbl::Posed::NotOurs, "nothing published: nothing done");
    table.publish({{reinterpret_cast<uintptr_t>(locals), thick}});
    write<uint32_t>(hierarchy.data() + kAt.hierarchy_count, kbl::kJoints + 1);
    check(kbl::on_matrices(out_span, in_span, hierarchy.data(), table, kAt) == kbl::Posed::NotThisPose &&
              !std::memcmp(m[0].m, was[0].m, sizeof m[0].m * m.size()),
          "a pose of another joint count is left alone");
    write<uint32_t>(hierarchy.data() + kAt.hierarchy_count, kbl::kJoints);
    check(kbl::on_matrices(out_span, in_span, hierarchy.data(), table, kAt) == kbl::Posed::Applied, "its pose");
    check(near(skel::len(m[40].row(1)), 2) && near(skel::len(m[40].row(0)), 1) && near(skel::len(m[41].row(1)), 1),
          "the thick bone's matrix and no other");
}

void a_handle_names_its_pose() {
    // the store's members and a shard's at offsets of the test's own
    const kbl::StoreLayout at{0, 8, 16, 24, 6, 0, 8, 32, 8, 0, 4, 32, 40};
    std::vector<uint8_t> store(64), shards(2 * 64), entries(4 * 32), locals(16 * kbl::kLocalBytes), matrices(16 * kbl::kMatrixBytes);
    write<uint64_t>(store.data() + at.shard_shift, 2);   // four slots a shard
    write<uint64_t>(store.data() + at.slot_mask, 3);
    write<uint64_t>(store.data() + at.shard_count, 2);
    write<uint8_t*>(store.data() + at.shards, shards.data());
    write<uint8_t*>(store.data() + at.locals, locals.data());
    write<uint8_t*>(store.data() + at.matrices, matrices.data());
    write<uint64_t>(shards.data() + 64 + at.shard_slots, 3);
    write<uint8_t*>(shards.data() + 64 + at.shard_entries, entries.data());
    uint8_t* entry = entries.data() + 2 * at.entry_stride;
    write<uint32_t>(entry, 0x80000005u);  // generation 5, with the slot's flag bit
    write<uint32_t>(entry + at.entry_pose + at.pose_start, 7);
    write<uint32_t>(entry + at.entry_pose + at.pose_count, 102);
    kbl::PoseRecord r;
    const uint32_t handle = 5u << 16 | 6u;  // shard 1, slot 2
    check(kbl::find_pose(store.data(), handle, at, &r) && r.joints == 102 && r.locals == locals.data() + 7 * kbl::kLocalBytes &&
              r.matrices == matrices.data() + 7 * kbl::kMatrixBytes,
          "the handle's joints and matrices");
    check(!kbl::find_pose(store.data(), 4u << 16 | 6u, at, &r), "another generation");
    check(!kbl::find_pose(store.data(), 5u << 16 | 7u, at, &r), "a slot past the shard's");
    check(!kbl::find_pose(store.data(), 5u << 16 | 10u, at, &r), "a shard past the store's");
    check(!kbl::find_pose(store.data(), 0, at, &r) && !kbl::find_pose(nullptr, handle, at, &r), "no handle, no store");
}

void the_state_the_game_goes_by() {
    check(kbl::effective({5, 8, 1, false}) == 5, "no sequence runs: the actor's own");
    check(kbl::effective({5, 8, 1, true}) == 12, "with one: what it sets, without what it takes away");
}

void where_a_bone_was_drawn() {
    skel::Body b;
    b.turn(1, skel::about(0, 1, 0, 40));
    b.turn(3, skel::about(1, 0, 0, -30));
    b.sizes[3 * 4] = 1.5f;  // a size in the axes does not turn the bone
    const auto m = skel::matrices(b);
    kbl::Placed at;
    at.position[0] = 1000, at.position[1] = 50, at.position[2] = -20;
    at.turn = skel::about(0, 1, 0, 90);
    at.scale = {2, 2, 2};
    float local[12] = {};
    std::memcpy(local, b.turns + 12, 16), std::memcpy(local + 4, b.places + 12, 12), std::memcpy(local + 8, b.sizes + 12, 12);
    KilnBoneDrawn d{};
    kbl::drawn_of(at, m[3].m, local, &d);
    const kbc::Vec3 p = kbl::rotate(at.turn, {m[3].m[12] * 2, m[3].m[13] * 2, m[3].m[14] * 2});
    check(std::fabs(d.world[0] - (1000 + p.x)) < 1e-4 && std::fabs(d.world[1] - (50 + p.y)) < 1e-4 &&
              std::fabs(d.world[2] - (-20 + p.z)) < 1e-4,
          "the place in the world");
    check(same_turn({d.rotation[0], d.rotation[1], d.rotation[2], d.rotation[3]}, kbc::mul(at.turn, model_turn(b, 3)), 1e-4f),
          "the turn in the world");
    check(near(d.local_position[0], 0.42f) && near(d.local_scale[0], 1.5f), "the joint relative to its parent");
}

void the_published_table() {
    kbl::Published<int> table;
    check(!table.find(5) && !table.live(), "empty");
    table.publish({{5, std::make_shared<const int>(50)}, {6, std::make_shared<const int>(60)}, {0, std::make_shared<const int>(1)}});
    check(table.live() == 2 && *table.find(5) == 50 && *table.find(6) == 60 && !table.find(7) && !table.find(0), "two rows");
    table.publish({{6, std::make_shared<const int>(61)}});
    check(!table.find(5) && *table.find(6) == 61, "a row that is gone is gone");
    std::vector<kbl::Published<int>::Row> many;
    for (uint32_t i = 1; i <= 5000; ++i) many.push_back({i, std::make_shared<const int>(int(i))});
    table.publish(many);
    bool all = table.live() == 5000 && !table.find(5001);
    for (uint32_t i = 1; i <= 5000; ++i) all = all && table.find(i) && *table.find(i) == int(i);
    check(all, "it grows with what it is given");
    table.publish({{6, std::make_shared<const int>(62)}});
    check(table.live() == 1 && *table.find(6) == 62 && !table.find(5000), "and takes little again");
    table.publish({});
    check(!table.live() && !table.find(1), "emptied");
}

// Readers on many threads against one writer: a value is whole or not there.
void swapped_while_read() {
    kbl::Published<std::vector<int>> table;
    std::atomic<bool> stop{false};
    std::atomic<uint64_t> torn{0}, seen{0};
    std::vector<std::thread> readers;
    for (int r = 0; r < 4; ++r)
        readers.emplace_back([&] {
            while (!stop.load()) {
                for (uintptr_t key = 1; key <= 8; ++key)
                    if (const auto v = table.find(key)) {
                        ++seen;
                        for (int x : *v)
                            if (x != v->front()) ++torn;
                        if (v->front() / 100 != int(key)) ++torn;
                    }
            }
        });
    // key 1 is in every table: a reader that misses it was told so by a table the writer was in
    std::atomic<uint64_t> missed{0};
    table.publish({{1, std::make_shared<const std::vector<int>>(64, 100)}});
    readers.emplace_back([&] {
        while (!stop.load())
            if (!table.find(1)) ++missed;
    });
    const auto until = std::chrono::steady_clock::now() + std::chrono::milliseconds(500);
    for (int round = 0; std::chrono::steady_clock::now() < until; ++round) {
        std::vector<kbl::Published<std::vector<int>>::Row> rows;
        for (uintptr_t key = 1; key <= 8; ++key)
            if (key == 1 || (round + key) % 3) rows.push_back({key, std::make_shared<const std::vector<int>>(64, int(key * 100 + round % 100))});
        // every now and then far more than before: it grows while it is read
        for (uintptr_t key = 100; round % 50 == 49 && key < 100 + uintptr_t(std::min(round, 3000)); ++key)
            rows.push_back({key, rows.front().second});
        table.publish(rows);
    }
    stop.store(true);
    for (auto& t : readers) t.join();
    check(torn.load() == 0 && seen.load() > 0, "no reader saw a torn or a wrong value");
    check(missed.load() == 0, "what is in every table is found in every look");
}

}  // namespace

int main(int argc, char** argv) {
    if (argc > 1 && std::string(argv[1]) == "--threads-only") {
        swapped_while_read();
    } else {
        the_last_evaluation_only();
        what_it_never_touches();
        weights_and_fades();
        direction_is_kept();
        two_mods_on_one_bone();
        a_fault_leaves_the_table_free();
        matrices_by_their_locals();
        a_handle_names_its_pose();
        the_state_the_game_goes_by();
        where_a_bone_was_drawn();
        the_published_table();
        swapped_while_read();
    }
    if (g_fail) {
        std::fprintf(stderr, "bone_layer_test: %d failed\n", g_fail);
        return 1;
    }
    std::puts("bone_layer_test: ok");
    return 0;
}
