// SPDX-License-Identifier: MIT
// kiln.world.area's logic on the host (area_core.h): the lease budgets and refusals, owner scoping, expiry and the end
// reasons, the points the hooks read (one writer, readers that never see a torn point), and what each hook does to the
// game's bytes, on a fake layout and on the layout sigdb captures on server 26430253 / 27054986 (world-area.json).
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <thread>
#include <vector>

#include "../area_core.h"

static int g_fail = 0;
#define CHECK(c)                                                         \
    do {                                                                 \
        if (!(c)) {                                                      \
            std::fprintf(stderr, "%s:%d: CHECK(%s)\n", __FILE__, __LINE__, #c); \
            ++g_fail;                                                    \
        }                                                                \
    } while (0)

namespace {

constexpr uint32_t kAll = KILN_WORLD_AREA_CELLS | KILN_WORLD_AREA_CREATURES | KILN_WORLD_AREA_RELEVANT;

KilnWorldAreaRequest req(double x, double z, double r, uint32_t slot = KILN_WORLD_AREA_NO_PLAYER, uint32_t seconds = 0) {
    KilnWorldAreaRequest q{};
    q.size = sizeof q;
    q.player_slot = slot;
    q.center = KilnVec3{x, 10.0, z};
    q.radius = r;
    q.seconds = seconds;
    return q;
}

void requests() {
    auto ok = req(100, 100, 64);
    CHECK(kw_area::valid_request(&ok));
    CHECK(!kw_area::valid_request(nullptr));
    auto r = ok;
    r.size = 40;
    CHECK(!kw_area::valid_request(&r));
    r = ok, r.radius = 0.5;
    CHECK(!kw_area::valid_request(&r));
    r = ok, r.radius = 257;
    CHECK(!kw_area::valid_request(&r));
    r = ok, r.radius = NAN;
    CHECK(!kw_area::valid_request(&r));
    r = ok, r.center.x = INFINITY;
    CHECK(!kw_area::valid_request(&r));
    r = ok, r.center.z = 3e9;  // past 32.32 fixed point
    CHECK(!kw_area::valid_request(&r));
    r = ok, r.seconds = KILN_WORLD_AREA_MAX_SECONDS + 1;
    CHECK(!kw_area::valid_request(&r));
    r = ok, r.seconds = KILN_WORLD_AREA_MAX_SECONDS;
    CHECK(kw_area::valid_request(&r));
    r = ok, r.reserved = 1;
    CHECK(!kw_area::valid_request(&r));
    CHECK(kw_area::lifetime_ms(0) == KILN_WORLD_AREA_DEFAULT_SECONDS * 1000ull);
    CHECK(kw_area::lifetime_ms(5) == 5000);
}

void budgets() {
    kw_area::Table t;
    uint64_t id = 0;
    uint32_t parts = 0;
    auto r = req(10, 10, 32);
    // no world, nothing here
    CHECK(t.keep(1, r, 0, kAll, 16, false, &id, &parts) == KILN_WORLD_AREA_REFUSED_NO_WORLD);
    CHECK(t.keep(1, r, 0, 0, 16, true, &id, &parts) == KILN_WORLD_AREA_REFUSED_NO_PARTS);
    // relevance alone, no player: nothing for this lease
    CHECK(t.keep(1, r, 0, KILN_WORLD_AREA_RELEVANT, 16, true, &id, &parts) == KILN_WORLD_AREA_REFUSED_NO_PARTS);
    // no player: cells and creatures
    CHECK(t.keep(1, r, 0, kAll, 16, true, &id, &parts) == KILN_WORLD_AREA_REFUSED_NONE);
    CHECK(id != 0 && parts == (KILN_WORLD_AREA_CELLS | KILN_WORLD_AREA_CREATURES));
    // a player: all three; a second lease for the same player is refused, another player is fine
    auto p3 = req(10, 10, 32, 3);
    CHECK(t.keep(1, p3, 0, kAll, 16, true, &id, &parts) == KILN_WORLD_AREA_REFUSED_NONE && parts == kAll);
    CHECK(t.keep(2, p3, 0, kAll, 16, true, &id, &parts) == KILN_WORLD_AREA_REFUSED_PLAYER_TAKEN);
    CHECK(t.keep(2, req(1, 1, 8, 4), 0, kAll, 16, true, &id, &parts) == KILN_WORLD_AREA_REFUSED_NONE);
    // a slot past the game's hot points, while relevance is here
    CHECK(t.keep(2, req(1, 1, 8, 16), 0, kAll, 16, true, &id, &parts) == KILN_WORLD_AREA_REFUSED_PLAYER_SLOT);
    // ... and while it is not: the lease gets what is here
    CHECK(t.keep(2, req(1, 1, 8, 16), 0, KILN_WORLD_AREA_CELLS, 16, true, &id, &parts) == KILN_WORLD_AREA_REFUSED_NONE &&
          parts == KILN_WORLD_AREA_CELLS);
    // per owner: owner 1 holds 2, six more, then OwnerLimit
    for (int i = 0; i < 6; ++i) CHECK(t.keep(1, r, 0, kAll, 16, true, &id, &parts) == KILN_WORLD_AREA_REFUSED_NONE);
    CHECK(t.keep(1, r, 0, kAll, 16, true, &id, &parts) == KILN_WORLD_AREA_REFUSED_OWNER_LIMIT);
    // the server's total: 8 (owner 1) + 2 (owner 2) so far; owners 3.. fill to 32, then TooMany
    uint32_t held = 10;
    for (KilnOwner o = 3; held < kw_area::kMaxLeases; ++o)
        for (uint32_t k = 0; k < kw_area::kMaxPerOwner && held < kw_area::kMaxLeases; ++k, ++held)
            CHECK(t.keep(o, r, 0, kAll, 16, true, &id, &parts) == KILN_WORLD_AREA_REFUSED_NONE);
    CHECK(t.live_count() == kw_area::kMaxLeases);
    CHECK(t.keep(99, r, 0, kAll, 16, true, &id, &parts) == KILN_WORLD_AREA_REFUSED_TOO_MANY);
    CHECK(std::strcmp(kw_area::refusal_name(KILN_WORLD_AREA_REFUSED_TOO_MANY), "TooMany") == 0);
    CHECK(std::strcmp(kw_area::refusal_name(KILN_WORLD_AREA_REFUSED_PLAYER_TAKEN), "PlayerTaken") == 0);
    // the world stops: every lease ends, room again
    CHECK(t.end_all(KILN_WORLD_AREA_END_WORLD_STOPPED) == kw_area::kMaxLeases);
    CHECK(t.live_count() == 0);
    CHECK(t.keep(99, r, 0, kAll, 16, true, &id, &parts) == KILN_WORLD_AREA_REFUSED_NONE);
}

void lifetimes() {
    kw_area::Table t;
    uint64_t a = 0, b = 0, c = 0;
    uint32_t parts = 0;
    CHECK(t.keep(1, req(10, 10, 32, KILN_WORLD_AREA_NO_PLAYER, 10), 1000, kAll, 16, true, &a, &parts) == 0);
    CHECK(t.keep(1, req(20, 20, 32, 2, 60), 1000, kAll, 16, true, &b, &parts) == 0);
    CHECK(t.keep(2, req(30, 30, 32), 1000, kAll, 16, true, &c, &parts) == 0);
    KilnWorldAreaInfo i{};
    CHECK(t.info(a, 1500, &i) && i.end == KILN_WORLD_AREA_LIVE && i.ms_left == 9500 && i.radius == 32 && i.center.x == 10);
    CHECK(t.info(b, 1500, &i) && i.player_slot == 2 && i.parts == kAll);
    // only the owner renews or releases
    CHECK(!t.renew(2, a, 20, 1500));
    CHECK(!t.release(2, a));
    CHECK(t.renew(1, a, 20, 5000));
    CHECK(t.info(a, 5000, &i) && i.ms_left == 20000);
    // expiry: b's 60 s run out at 61000; a's new end is 25000
    CHECK(t.expire(24999) == 0);
    CHECK(t.expire(25000) == 1);
    CHECK(t.info(a, 25000, &i) && i.end == KILN_WORLD_AREA_END_EXPIRED && i.ms_left == 0 && i.parts == 0);
    CHECK(!t.renew(1, a, 20, 25000));  // ended: renew finds nothing
    // the owner retires: its leases end, not the others'
    CHECK(t.end_owner(1) == 1);
    CHECK(t.info(b, 26000, &i) && i.end == KILN_WORLD_AREA_END_OWNER_RETIRED);
    CHECK(t.info(c, 26000, &i) && i.end == KILN_WORLD_AREA_LIVE);
    CHECK(t.release(2, c));
    CHECK(!t.release(2, c));  // twice: not found
    CHECK(t.info(c, 26000, &i) && i.end == KILN_WORLD_AREA_END_RELEASED);
    CHECK(!t.info(12345, 0, &i));
    // a part that faulted drops out of the live leases
    uint64_t d = 0;
    CHECK(t.keep(3, req(1, 1, 8, 5), 0, kAll, 16, true, &d, &parts) == 0);
    t.drop_part(KILN_WORLD_AREA_RELEVANT);
    CHECK(t.info(d, 0, &i) && i.parts == (KILN_WORLD_AREA_CELLS | KILN_WORLD_AREA_CREATURES));
    kw_area::Point pts[kw_area::kMaxLeases];
    uint64_t rev1 = 0, rev2 = 0;
    CHECK(t.points(pts, &rev1) == 1 && pts[0].slot == 5 && !(pts[0].parts & KILN_WORLD_AREA_RELEVANT));
    CHECK(t.points(pts, &rev2) == 1 && rev1 == rev2);
    t.release(3, d);
    CHECK(t.points(pts, &rev2) == 0 && rev2 != rev1);
    // a lease names a slot: once the slot had a player and then has none, the lease ends PLAYER_LEFT
    uint64_t e = 0, f = 0;
    CHECK(t.keep(5, req(1, 1, 8, 3), 0, kAll, 16, true, &e, &parts) == 0);
    CHECK(t.keep(5, req(1, 1, 8), 0, kAll, 16, true, &f, &parts) == 0);  // no player: never ends this way
    const uint64_t bit3 = uint64_t{1} << 3;
    CHECK(t.players(bit3, 0) == 0);     // nobody in the slot yet (joining): it waits
    CHECK(t.players(0, 0) == 0);        // the slot was not looked at
    CHECK(t.players(bit3, bit3) == 0);  // the player is there
    CHECK(t.players(0, 0) == 0);
    CHECK(t.players(bit3 | 1, 1) == 1); // gone
    CHECK(t.info(e, 0, &i) && i.end == KILN_WORLD_AREA_END_PLAYER_LEFT);
    CHECK(t.info(f, 0, &i) && i.end == KILN_WORLD_AREA_LIVE);
    CHECK(t.release(5, f));
    // the ended list keeps the last 64
    uint64_t first = 0, id = 0;
    for (int k = 0; k < 70; ++k) {
        CHECK(t.keep(4, req(1, 1, 8), 0, kAll, 16, true, &id, &parts) == 0);
        if (!k) first = id;
        CHECK(t.release(4, id));
    }
    CHECK(!t.info(first, 0, &i));
    CHECK(t.info(id, 0, &i) && i.end == KILN_WORLD_AREA_END_RELEASED);
}

void published() {
    kw_area::Published p;
    kw_area::Point out[kw_area::kMaxLeases];
    uint32_t n = 99;
    CHECK(p.empty() && p.read(out, &n) && n == 0);
    kw_area::Point in[3] = {{1, 2, 3, 4, 7, 1}, {5, 6, 7, 8, KILN_WORLD_AREA_NO_PLAYER, 3}, {9, 9, 9, 9, 0, 4}};
    p.publish(in, 3);
    CHECK(!p.empty() && p.read(out, &n) && n == 3 && out[1].x == 5 && out[1].slot == KILN_WORLD_AREA_NO_PLAYER && out[2].parts == 4);
    // one writer, several readers: a reader sees every point whole (x = y = z = radius = slot = parts)
    std::atomic<bool> stop{false};
    std::atomic<int> torn{0}, reads{0};
    std::vector<std::thread> readers;
    const kw_area::Point whole[1] = {{0, 0, 0, 0, 0, 0}};
    p.publish(whole, 1);  // the points above differ field to field: a reader starting now must not see them
    CHECK(p.read(out, &n) && n == 1);
    for (int r = 0; r < 3; ++r)
        readers.emplace_back([&] {
            kw_area::Point got[kw_area::kMaxLeases];
            uint32_t c = 0;
            while (!stop.load()) {
                if (!p.read(got, &c)) continue;
                reads.fetch_add(1);
                for (uint32_t i = 0; i < c; ++i)
                    if (got[i].x != got[i].y || got[i].x != got[i].radius || got[i].slot != static_cast<uint32_t>(got[i].x) ||
                        got[i].parts != static_cast<uint32_t>(got[i].x))
                        torn.fetch_add(1);
            }
        });
    kw_area::Point w[kw_area::kMaxLeases];
    for (uint32_t k = 1; k < 20000; ++k) {
        const uint32_t c = k % kw_area::kMaxLeases + 1;
        for (uint32_t i = 0; i < c; ++i) w[i] = kw_area::Point{double(k), double(k), double(k), double(k), k, k};
        p.publish(w, c);
    }
    stop = true;
    for (auto& t : readers) t.join();
    CHECK(torn.load() == 0);
    CHECK(reads.load() > 0);
}

void cells() {
    CHECK(kw_area::cell_touches(256, 256, 256, 300, 300, 1));     // inside
    CHECK(!kw_area::cell_touches(0, 0, 256, 300, 300, 10));       // 44, 44 from the corner
    CHECK(kw_area::cell_touches(0, 0, 256, 300, 300, 63));        // 62.2 m
    CHECK(!kw_area::cell_touches(0, 0, 256, 300, 300, 62));
    CHECK(kw_area::cell_touches(0, 0, 256, 270, 100, 14) && !kw_area::cell_touches(0, 0, 256, 270, 100, 13.9));  // an edge
    double x0 = 0, z0 = 0;
    CHECK(kw_area::cell_corner(1 + 1 * 40, 40, 256, &x0, &z0) && x0 == 256 && z0 == 256);
    CHECK(kw_area::cell_corner(40 * 3 + 7, 40, 256, &x0, &z0) && x0 == 7 * 256 && z0 == 3 * 256);
    CHECK(!kw_area::cell_corner(5, 0, 256, &x0, &z0));
    CHECK(!kw_area::cell_corner(5, 5000, 256, &x0, &z0));
    kw_area::Point p[2] = {{300, 0, 300, 10, KILN_WORLD_AREA_NO_PLAYER, KILN_WORLD_AREA_CELLS},
                           {1000, 0, 1000, 256, KILN_WORLD_AREA_NO_PLAYER, KILN_WORLD_AREA_CREATURES}};
    CHECK(kw_area::keeps_cell(p, 2, 256, 256, 256));
    CHECK(!kw_area::keeps_cell(p, 2, 0, 0, 256));
    CHECK(!kw_area::keeps_cell(p, 2, 768, 768, 256));  // the second point does not hold cells
    p[1].parts |= KILN_WORLD_AREA_CELLS;
    CHECK(kw_area::keeps_cell(p, 2, 768, 768, 256));
}

// A small fake storage: hot points at 0x10 (12 bytes a slot: x, z, set), send states of 32 bytes (in use at 0, player
// at 4, factor at 24).
kw_area::Layout fake_layout() {
    kw_area::Layout L;
    L.hot_x = 0x10, L.hot_z = 0x14, L.hot_set = 0x18, L.hot_stride = 12, L.hot_count = 16;
    L.send_states = 0x200, L.states_data = 8, L.states_count = 0x10, L.state_stride = 32, L.state_player = 4, L.state_factor = 24;
    L.list_count = 8, L.list_capacity = 0x10, L.entry_stride = 0x40, L.entry_id = 0, L.entry_transform = 8;
    L.tf_position = 0, L.tf_w = 24 + 12, L.tf_scale = 40;
    L.cell_grid = 0x300, L.grid_columns = 0x10, L.cell_index = 0x30, L.cell_size = 256;
    return L;
}

void relevance() {
    const kw_area::Layout L = fake_layout();
    CHECK(kw_area::relevance_layout_ok(L));
    uint8_t states[3 * 32] = {};
    auto state = [&](int i, uint8_t used, uint8_t player, float f) {
        states[i * 32] = used;
        states[i * 32 + 4] = player;
        std::memcpy(states + i * 32 + 24, &f, 4);
    };
    state(0, 1, 0, 1.0f);
    state(1, 1, 3, 0.4f);
    state(2, 0, 5, 0.2f);  // not in use
    CHECK(kw_area::send_factor(states, 3, 0, L) == 1.0f);
    CHECK(kw_area::send_factor(states, 3, 3, L) == 0.4f);
    CHECK(std::isnan(kw_area::send_factor(states, 3, 5, L)));
    CHECK(std::isnan(kw_area::send_factor(states, 3, 9, L)));
    CHECK(std::isnan(kw_area::send_factor(nullptr, 3, 0, L)));
    CHECK(std::isnan(kw_area::send_factor(states, 65, 0, L)));  // a count no game has: another layout
    CHECK(kw_area::player_present(states, 3, 0, L) && kw_area::player_present(states, 3, 3, L));
    CHECK(!kw_area::player_present(states, 3, 5, L) && !kw_area::player_present(states, 3, 9, L));
    CHECK(!kw_area::send_shrunk(1.0f) && kw_area::send_shrunk(0.4f) && !kw_area::send_shrunk(NAN) && !kw_area::send_shrunk(0.0f));
    std::vector<uint8_t> storage(0x400, 0);
    kw_area::Point p{1234.7, 50, -20.2, 64, 2, KILN_WORLD_AREA_RELEVANT};
    CHECK(kw_area::set_hot_point(storage.data(), L, p));
    int32_t x = 0, z = 0;
    std::memcpy(&x, storage.data() + 0x10 + 2 * 12, 4);
    std::memcpy(&z, storage.data() + 0x14 + 2 * 12, 4);
    CHECK(x == 1234 && z == -21 && storage[0x18 + 2 * 12] == 1);
    // the game set it this step: left alone
    p.x = 1;
    CHECK(!kw_area::set_hot_point(storage.data(), L, p));
    std::memcpy(&x, storage.data() + 0x10 + 2 * 12, 4);
    CHECK(x == 1234);
    // slot 1's bytes untouched
    for (int k = 0; k < 12; ++k) CHECK(storage[0x10 + 12 + k] == 0);
}

void creatures() {
    const kw_area::Layout L = fake_layout();
    CHECK(kw_area::creatures_layout_ok(L));
    uint8_t data[2 * 0x40];
    std::memset(data, 0xcc, sizeof data);
    uint64_t count = 1;
    kw_area::Point p{100.5, 20.25, -300.75, 32, KILN_WORLD_AREA_NO_PLAYER, KILN_WORLD_AREA_CREATURES};
    CHECK(kw_area::append_creature_point(data, &count, 2, L, p));
    CHECK(count == 2);
    for (int k = 0; k < 0x40; ++k) CHECK(data[k] == 0xcc);  // the player's entry
    const uint8_t* e = data + 0x40;
    int64_t pos[3];
    std::memcpy(pos, e + 8, sizeof pos);
    CHECK(pos[0] == int64_t(100.5 * 4294967296.0) && pos[1] == int64_t(20.25 * 4294967296.0) && pos[2] == int64_t(-300.75 * 4294967296.0));
    float w = 0, s[3] = {};
    std::memcpy(&w, e + 8 + 36, 4);
    std::memcpy(s, e + 8 + 40, 12);
    CHECK(w == 1.0f && s[0] == 1.0f && s[1] == 1.0f && s[2] == 1.0f);
    uint32_t id = 7;
    std::memcpy(&id, e, 4);
    CHECK(id == 0);
    float qx = 1;
    std::memcpy(&qx, e + 8 + 24, 4);
    CHECK(qx == 0.0f);
    // full: nothing written
    CHECK(!kw_area::append_creature_point(data, &count, 2, L, p));
    CHECK(count == 2);
    CHECK(!kw_area::append_creature_point(nullptr, &count, 4, L, p));
    // a transform that does not fit the entry
    kw_area::Layout bad = L;
    bad.entry_stride = 0x30;
    CHECK(!kw_area::creatures_layout_ok(bad));
    // the hook reads the list's data pointer at +0: a build whose captured count and capacity are not the second and
    // third fields (a field in front of them, a gap between them) is a list Kiln does not know, so creatures are off
    bad = L;
    bad.list_count = 0x10, bad.list_capacity = 0x18;
    CHECK(!kw_area::creatures_layout_ok(bad));
    bad = L;
    bad.list_capacity = 0x18;
    CHECK(!kw_area::creatures_layout_ok(bad));
}

// The layout sigdb captures on every pinned build (server 26430253 and 27054986, client 26430625, 27054636, 27063612:
// the same numbers) with keen::WorldTransform as kiln.types reflects it (position +0, orientation +24 with w at +12,
// scale +40), as area.cpp builds it.
void captured_layout() {
    kw_area::Layout L;
    L.hot_x = 0x7ddc10, L.hot_z = 0x7ddc14, L.hot_set = 0x7ddc18, L.hot_stride = 12, L.hot_count = 0x10;
    L.send_states = 0x7bc2c8, L.states_count = 0x10, L.states_data = 0x8, L.state_player = 0x4, L.state_stride = 0x125850,
    L.state_factor = 0x125844;
    L.list_count = 8, L.list_capacity = 0x10, L.entry_stride = 0x40;
    L.entry_id = 0x40 + static_cast<int8_t>(0xc0), L.entry_transform = 0x40 + static_cast<int8_t>(0xc8);
    L.tf_position = 0, L.tf_w = 24 + 12, L.tf_scale = 40;
    L.cell_grid = 0x7bc028, L.grid_columns = 0x10, L.cell_index = 0x30, L.cell_size = 256;
    CHECK(L.entry_id == 0 && L.entry_transform == 8);  // Town Portals 2.0.4: id at +0, x, y, z at +8, +0x10, +0x18
    CHECK(kw_area::relevance_layout_ok(L));
    CHECK(kw_area::creatures_layout_ok(L));
    CHECK(kw_area::cells_layout_ok(L));
    // ... his floats 1.0 at +0x2c..+0x38: the orientation's w and the scale
    CHECK(L.entry_transform + L.tf_w == 0x2c && L.entry_transform + L.tf_scale == 0x30);
}

}  // namespace

// A player's send factor held at 0 for 300 ms and given back (Resends, send_factor_at).
void resends() {
    const kw_area::Layout L = fake_layout();
    CHECK(kw_area::send_layout_ok(L));
    uint8_t states[2 * 32] = {};
    states[0] = 1, states[4] = 3;
    CHECK(kw_area::send_factor_at(states, 2, 3, L) == states + 24);
    CHECK(kw_area::send_factor_at(states, 2, 4, L) == nullptr);
    CHECK(kw_area::send_factor_at(states, 65, 3, L) == nullptr);
    CHECK(kw_area::send_factor_at(nullptr, 2, 3, L) == nullptr);

    kw_area::Resends r;
    CHECK(!r.any());
    CHECK(std::isnan(r.step(3, 0.8f, 1000)));  // none runs: nothing is written
    CHECK(!r.start(3, 7, 0.0f, 1000) && !r.start(3, 7, NAN, 1000) && !r.start(64, 7, 1.0f, 1000) && !r.any());
    CHECK(r.start(3, 7, 0.8f, 1000) && r.any());
    CHECK(r.start(3, 8, 0.0f, 1001));  // one runs already: a second adds nothing
    CHECK(r.saved(3) == 0.8f && std::isnan(r.saved(4)));
    CHECK(r.step(3, 0.8f, 1000) == 0.0f);
    CHECK(r.step(3, 0.1f, 1299) == 0.0f);
    CHECK(r.step(3, 0.1f, 1300) == 0.8f);  // what the game made of the 0: the old factor goes back
    CHECK(!r.any() && std::isnan(r.step(3, 0.8f, 1301)));
    // another factor was set meanwhile: it stays
    CHECK(r.start(3, 7, 0.8f, 2000));
    CHECK(r.step(3, 0.8f, 2000) == 0.0f);
    CHECK(std::isnan(r.step(3, 0.5f, 2300)) && !r.any());
    // the server stood still between the call and the next step: the 300 ms run from the first 0, else nothing is resent
    CHECK(r.start(3, 7, 0.8f, 2400));
    CHECK(r.step(3, 0.6f, 2900) == 0.0f);
    CHECK(r.saved(3) == 0.6f);  // the game cut it before the first 0: that is what goes back
    CHECK(r.step(3, 0.1f, 3199) == 0.0f);
    CHECK(r.step(3, 0.1f, 3200) == 0.6f && !r.any());
    // its owner goes before anything was written: nothing is
    CHECK(r.start(3, 7, 0.1f, 2000));
    r.retire(7);
    CHECK(std::isnan(r.step(3, 0.1f, 2016)) && !r.any());
    // the hook goes off after a fault: who is held at 0 gets the old factor back at once, nobody else is written to
    CHECK(r.start(3, 7, 0.8f, 2100) && r.start(4, 7, 0.9f, 2100) && r.start(5, 7, 0.7f, 2100));
    CHECK(r.step(3, 0.8f, 2100) == 0.0f && r.step(4, 0.9f, 2100) == 0.0f);
    CHECK(r.give_up(3, 0.1f) == 0.8f && std::isnan(r.give_up(3, 0.1f)));
    CHECK(std::isnan(r.give_up(4, 0.5f)));  // the game set another meanwhile
    CHECK(std::isnan(r.give_up(5, 0.7f)));  // no 0 was written yet
    CHECK(std::isnan(r.give_up(6, 0.1f)) && std::isnan(r.give_up(64, 0.1f)) && !r.any());
    // the owner retires: back at the next step, before the time is up; another owner's goes on
    CHECK(r.start(3, 7, 1.0f, 3000) && r.start(4, 9, 1.0f, 3000));
    CHECK(r.step(3, 1.0f, 3000) == 0.0f);
    r.retire(7);
    CHECK(r.step(3, 0.1f, 3016) == 1.0f);
    CHECK(r.step(4, 1.0f, 3016) == 0.0f && r.any());
    // the player leaves: nothing is written
    CHECK(std::isnan(r.step(4, NAN, 3032)) && !r.any());
    CHECK(r.start(5, 7, 1.0f, 4000));
    r.clear();
    CHECK(!r.any() && std::isnan(r.step(5, 1.0f, 4000)));
    // the game's send distances as read: nothing, and what is no distance, is "not known"
    const float good = 100.0f, zero = 0.0f, odd = NAN, huge = 1e9f;
    CHECK(kw_area::send_metres(&good) == 100.0f);
    CHECK(kw_area::send_metres(nullptr) == 0 && kw_area::send_metres(&zero) == 0);
    CHECK(kw_area::send_metres(&odd) == 0 && kw_area::send_metres(&huge) == 0);
}

int main() {
    requests();
    budgets();
    lifetimes();
    published();
    cells();
    relevance();
    creatures();
    captured_layout();
    resends();
    if (g_fail) {
        std::fprintf(stderr, "area_test: %d failed\n", g_fail);
        return 1;
    }
    std::printf("area_test: ok\n");
    return 0;
}
