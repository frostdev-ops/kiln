// SPDX-License-Identifier: MIT
// kiln.world.area's logic without the game (area.cpp binds it to the game; tests/area_test.cpp runs it on the host):
// the lease table with its budgets, expiry and owner scoping, the lock-free list of kept points the game's threads read,
// and the three things the hooks do with a point, on plain bytes whose layout area.cpp reads from sigdb and kiln.types.
// Every layout number comes in a Layout; nothing here knows a game offset.
#pragma once
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <mutex>

#include "services/kiln_world_area.h"

namespace kw_area {

constexpr uint32_t kMaxLeases = KILN_WORLD_AREA_MAX_LEASES;
constexpr uint32_t kMaxPerOwner = KILN_WORLD_AREA_MAX_PER_OWNER;
constexpr uint32_t kEndedKept = 64;  // ended leases info() still answers for
constexpr uint32_t kNoPlayer = KILN_WORLD_AREA_NO_PLAYER;

// One kept point as the hooks see it.
struct Point {
    double x = 0, y = 0, z = 0, radius = 0;
    uint32_t slot = kNoPlayer;  // the player whose hot point it is, or kNoPlayer
    uint32_t parts = 0;
};

struct Lease {
    uint64_t id = 0;
    KilnOwner owner = 0;
    Point point;
    uint64_t expires_ms = 0;
    uint32_t end = KILN_WORLD_AREA_LIVE;
    bool player_seen = false;  // RELEVANT: its slot has been seen with a player
};

// A coordinate the game's 32.32 fixed point (and the hot point's whole metres) can hold.
inline bool in_fixed_range(double v) { return std::isfinite(v) && std::fabs(v) < 2147483647.0; }
inline bool finite3(const KilnVec3& v) { return in_fixed_range(v.x) && in_fixed_range(v.y) && in_fixed_range(v.z); }

// The request's own checks (before any budget): false is KILN_ERR_INVALID_ARGUMENT. A centre is finite and in range.
inline bool valid_request(const KilnWorldAreaRequest* r) {
    return r && r->size >= sizeof(KilnWorldAreaRequest) && finite3(r->center) && std::isfinite(r->radius) &&
           r->radius >= KILN_WORLD_AREA_MIN_RADIUS && r->radius <= KILN_WORLD_AREA_MAX_RADIUS &&
           r->seconds <= KILN_WORLD_AREA_MAX_SECONDS && r->reserved == 0;
}
inline uint64_t lifetime_ms(uint32_t seconds) {
    return static_cast<uint64_t>(seconds ? seconds : KILN_WORLD_AREA_DEFAULT_SECONDS) * 1000u;
}

inline const char* refusal_name(uint32_t r) {
    switch (r) {
        case KILN_WORLD_AREA_REFUSED_NO_WORLD: return "NoWorld";
        case KILN_WORLD_AREA_REFUSED_TOO_MANY: return "TooMany";
        case KILN_WORLD_AREA_REFUSED_OWNER_LIMIT: return "OwnerLimit";
        case KILN_WORLD_AREA_REFUSED_PLAYER_TAKEN: return "PlayerTaken";
        case KILN_WORLD_AREA_REFUSED_NO_PARTS: return "NoParts";
        case KILN_WORLD_AREA_REFUSED_PLAYER_SLOT: return "PlayerSlot";
        default: return "";
    }
}

// The leases. Every member takes the table's lock; keep/renew/release run on the tick thread (area.cpp checks), info
// on any thread. `now` is milliseconds of one monotonic clock.
class Table {
public:
    // `available`: the parts this build has (and that have not faulted); `hot_count`: the game's hot points (player slots
    // past it cannot hold one); `world`: a live server world.
    uint32_t keep(KilnOwner owner, const KilnWorldAreaRequest& r, uint64_t now, uint32_t available, uint32_t hot_count,
                  bool world, uint64_t* id, uint32_t* parts) {
        std::lock_guard lock(mu_);
        if (!world) return KILN_WORLD_AREA_REFUSED_NO_WORLD;
        uint32_t want = available & (KILN_WORLD_AREA_CELLS | KILN_WORLD_AREA_CREATURES);
        if (r.player_slot != kNoPlayer) {
            if (r.player_slot >= hot_count && (available & KILN_WORLD_AREA_RELEVANT)) return KILN_WORLD_AREA_REFUSED_PLAYER_SLOT;
            want |= available & KILN_WORLD_AREA_RELEVANT;
        }
        if (!want) return KILN_WORLD_AREA_REFUSED_NO_PARTS;
        uint32_t live = 0, mine = 0;
        for (const Lease& l : live_) {
            if (!l.id) continue;
            ++live;
            if (l.owner == owner) ++mine;
            if ((want & KILN_WORLD_AREA_RELEVANT) && (l.point.parts & KILN_WORLD_AREA_RELEVANT) && l.point.slot == r.player_slot)
                return KILN_WORLD_AREA_REFUSED_PLAYER_TAKEN;
        }
        if (live >= kMaxLeases) return KILN_WORLD_AREA_REFUSED_TOO_MANY;
        if (mine >= kMaxPerOwner) return KILN_WORLD_AREA_REFUSED_OWNER_LIMIT;
        for (Lease& l : live_) {
            if (l.id) continue;
            l = Lease{};
            l.id = ++next_;
            l.owner = owner;
            l.point = Point{r.center.x, r.center.y, r.center.z, r.radius, r.player_slot, want};
            l.expires_ms = now + lifetime_ms(r.seconds);
            *id = l.id;
            *parts = want;
            ++revision_;
            return KILN_WORLD_AREA_REFUSED_NONE;
        }
        return KILN_WORLD_AREA_REFUSED_TOO_MANY;  // not reached: live < kMaxLeases left a free slot
    }

    bool renew(KilnOwner owner, uint64_t id, uint32_t seconds, uint64_t now) {
        std::lock_guard lock(mu_);
        Lease* l = find(owner, id);
        if (!l) return false;
        l->expires_ms = now + lifetime_ms(seconds);
        return true;
    }

    bool release(KilnOwner owner, uint64_t id) {
        std::lock_guard lock(mu_);
        Lease* l = find(owner, id);
        if (!l) return false;
        end(*l, KILN_WORLD_AREA_END_RELEASED);
        return true;
    }

    // Ends the leases of `owner` (it retires), every lease (the world stops), or those past their time; how many.
    uint32_t end_owner(KilnOwner owner) { return end_if([&](const Lease& l) { return l.owner == owner; }, KILN_WORLD_AREA_END_OWNER_RETIRED); }
    uint32_t end_all(uint32_t why) { return end_if([](const Lease&) { return true; }, why); }
    uint32_t expire(uint64_t now) { return end_if([&](const Lease& l) { return l.expires_ms <= now; }, KILN_WORLD_AREA_END_EXPIRED); }

    // What the hooks saw of the player slots (bit = slot): `known` the slots they could look at, `present` those with a
    // player. A RELEVANT lease whose slot had a player and now has none ends PLAYER_LEFT; how many.
    uint32_t players(uint64_t known, uint64_t present) {
        std::lock_guard lock(mu_);
        uint32_t n = 0;
        for (Lease& l : live_) {
            if (!l.id || !(l.point.parts & KILN_WORLD_AREA_RELEVANT) || l.point.slot >= 64 || !(known >> l.point.slot & 1)) continue;
            if (present >> l.point.slot & 1) l.player_seen = true;
            else if (l.player_seen) end(l, KILN_WORLD_AREA_END_PLAYER_LEFT), ++n;
        }
        return n;
    }

    // A part went off (its hook faulted): live leases stop getting it.
    void drop_part(uint32_t part) {
        std::lock_guard lock(mu_);
        for (Lease& l : live_)
            if (l.id && (l.point.parts & part)) l.point.parts &= ~part, ++revision_;
    }

    bool info(uint64_t id, uint64_t now, KilnWorldAreaInfo* out) const {
        std::lock_guard lock(mu_);
        const Lease* l = nullptr;
        for (const Lease& x : live_)
            if (x.id && x.id == id) l = &x;
        for (const Lease& x : ended_)
            if (!l && x.id && x.id == id) l = &x;
        if (!l) return false;
        out->end = l->end;
        out->parts = l->end == KILN_WORLD_AREA_LIVE ? l->point.parts : 0;
        out->player_slot = l->point.slot;
        out->center = KilnVec3{l->point.x, l->point.y, l->point.z};
        out->radius = l->point.radius;
        out->ms_left = l->end == KILN_WORLD_AREA_LIVE && l->expires_ms > now ? l->expires_ms - now : 0;
        return true;
    }

    uint32_t live_count() const {
        std::lock_guard lock(mu_);
        uint32_t n = 0;
        for (const Lease& l : live_) n += l.id != 0;
        return n;
    }

    // The live points, for publishing; returns how many (at most kMaxLeases). `revision` changes with every change.
    uint32_t points(Point* out, uint64_t* revision) const {
        std::lock_guard lock(mu_);
        uint32_t n = 0;
        for (const Lease& l : live_)
            if (l.id) out[n++] = l.point;
        *revision = revision_;
        return n;
    }

private:
    Lease* find(KilnOwner owner, uint64_t id) {
        for (Lease& l : live_)
            if (l.id && l.id == id && l.owner == owner) return &l;
        return nullptr;
    }
    void end(Lease& l, uint32_t why) {
        l.end = why;
        ended_[ended_next_++ % kEndedKept] = l;
        l = Lease{};
        ++revision_;
    }
    template <class F>
    uint32_t end_if(F pick, uint32_t why) {
        std::lock_guard lock(mu_);
        uint32_t n = 0;
        for (Lease& l : live_)
            if (l.id && pick(l)) end(l, why), ++n;
        return n;
    }

    mutable std::mutex mu_;
    Lease live_[kMaxLeases];
    Lease ended_[kEndedKept];
    uint32_t ended_next_ = 0;
    uint64_t next_ = 0;
    uint64_t revision_ = 0;
};

// The kept points for the game's threads: one writer (the tick thread), any number of readers (the despawn check runs on
// several worker threads at once), none of them waits. A reader retries while the writer is mid-copy.
class Published {
public:
    void publish(const Point* p, uint32_t n) {
        const uint32_t s = seq_.load(std::memory_order_relaxed);
        seq_.store(s + 1, std::memory_order_relaxed);  // odd: mid-write
        std::atomic_thread_fence(std::memory_order_release);
        count_.store(n, std::memory_order_relaxed);
        for (uint32_t i = 0; i < n && i < kMaxLeases; ++i) store(i, p[i]);
        std::atomic_thread_fence(std::memory_order_release);
        seq_.store(s + 2, std::memory_order_release);
    }
    // A consistent copy; false (n = 0) only when the writer kept writing through every try.
    bool read(Point* out, uint32_t* n) const {
        for (int attempt = 0; attempt < 8; ++attempt) {
            const uint32_t s = seq_.load(std::memory_order_acquire);
            if (s & 1u) continue;
            uint32_t c = count_.load(std::memory_order_relaxed);
            if (c > kMaxLeases) c = kMaxLeases;
            for (uint32_t i = 0; i < c; ++i) out[i] = load(i);
            std::atomic_thread_fence(std::memory_order_acquire);
            if (seq_.load(std::memory_order_relaxed) == s) return *n = c, true;
        }
        *n = 0;
        return false;
    }
    bool empty() const { return count_.load(std::memory_order_relaxed) == 0; }

private:
    // each field its own relaxed atomic, so a torn read is a retry, never undefined behaviour
    struct Slot {
        std::atomic<double> x{0}, y{0}, z{0}, radius{0};
        std::atomic<uint32_t> slot{kNoPlayer}, parts{0};
    };
    void store(uint32_t i, const Point& p) {
        Slot& s = slots_[i];
        s.x.store(p.x, std::memory_order_relaxed), s.y.store(p.y, std::memory_order_relaxed), s.z.store(p.z, std::memory_order_relaxed);
        s.radius.store(p.radius, std::memory_order_relaxed);
        s.slot.store(p.slot, std::memory_order_relaxed), s.parts.store(p.parts, std::memory_order_relaxed);
    }
    Point load(uint32_t i) const {
        const Slot& s = slots_[i];
        return Point{s.x.load(std::memory_order_relaxed), s.y.load(std::memory_order_relaxed), s.z.load(std::memory_order_relaxed),
                     s.radius.load(std::memory_order_relaxed), s.slot.load(std::memory_order_relaxed),
                     s.parts.load(std::memory_order_relaxed)};
    }
    std::atomic<uint32_t> seq_{0};
    std::atomic<uint32_t> count_{0};
    Slot slots_[kMaxLeases];
};

// ---- what the hooks do, on bytes ---------------------------------------------------------------------------------

// The layout area.cpp reads from sigdb (world/... names) and kiln.types (keen::WorldTransform); -1 = missing.
struct Layout {
    // relevance: storage + hot_x / hot_z / hot_set + slot * hot_stride; hot_count slots
    int64_t hot_x = -1, hot_z = -1, hot_set = -1, hot_stride = -1, hot_count = -1;
    // send states: storage + send_states -> block; block + states_data -> data, block + states_count -> count; a state of
    // state_stride bytes: in-use byte at +0, player index byte at state_player, factor (float) at state_factor
    int64_t send_states = -1, states_data = -1, states_count = -1, state_stride = -1, state_player = -1, state_factor = -1;
    // creatures: list {data at +0, count at list_count, capacity at list_capacity}; entries of entry_stride bytes, the
    // id at entry_id and the transform at entry_transform; in the transform the position (three i64, 32.32 metres) at
    // tf_position, the orientation's w (a float) at tf_w (-1: left zero), the scale (three floats) at tf_scale (-1: left
    // zero)
    int64_t list_count = -1, list_capacity = -1, entry_stride = -1, entry_id = -1, entry_transform = -1;
    int64_t tf_position = -1, tf_w = -1, tf_scale = -1;
    // cells: storage + cell_grid -> grid; grid + grid_columns (u32); cell + cell_index (u32); cell_size metres a side
    int64_t cell_grid = -1, grid_columns = -1, cell_index = -1, cell_size = -1;
};

// What reading and writing a player's send factor needs.
inline bool send_layout_ok(const Layout& L) {
    return L.send_states >= 0 && L.states_data >= 0 && L.states_count >= 0 && L.state_stride > 0 && L.state_player > 0 &&
           L.state_factor > 0 && L.state_factor + 4 <= L.state_stride && L.state_player < L.state_stride;
}
inline bool relevance_layout_ok(const Layout& L) {
    return L.hot_x >= 0 && L.hot_z >= 0 && L.hot_set >= 0 && L.hot_stride >= 9 && L.hot_count > 0 && L.hot_count <= 64 &&
           send_layout_ok(L);
}
inline bool creatures_layout_ok(const Layout& L) {
    // kiln-game-value: sigdb @world/DespawnGather.list: the hook reads the list's data pointer at its start, so the captured
    // count must be the field right after it and the capacity the one after that ({data, count, capacity}); a build that
    // moved them is a list Kiln does not know, and creatures stay off rather than guess where data is
    const bool list_shape = L.list_count == static_cast<int64_t>(sizeof(void*)) &&
                            L.list_capacity == L.list_count + static_cast<int64_t>(sizeof(uint64_t));
    return list_shape && L.entry_stride > 0 && L.entry_stride <= 0x400 && L.entry_id >= 0 &&
           L.entry_id + 4 <= L.entry_stride && L.entry_transform >= 0 && L.tf_position >= 0 &&
           L.entry_transform + L.tf_position + 24 <= L.entry_stride &&
           (L.tf_w < 0 || L.entry_transform + L.tf_w + 4 <= L.entry_stride) &&
           (L.tf_scale < 0 || L.entry_transform + L.tf_scale + 12 <= L.entry_stride);
}
inline bool cells_layout_ok(const Layout& L) {
    return L.cell_grid >= 0 && L.grid_columns >= 0 && L.cell_index >= 0 && L.cell_size > 0;
}

inline int64_t to_fixed(double metres) { return static_cast<int64_t>(std::llround(metres * 4294967296.0)); }

// Distance from (px, pz) to the square [x0, x0 + size] x [z0, z0 + size], against r: true when the circle touches it.
inline bool cell_touches(double x0, double z0, double size, double px, double pz, double r) {
    const double dx = std::fmax(std::fmax(x0 - px, 0.0), px - (x0 + size));
    const double dz = std::fmax(std::fmax(z0 - pz, 0.0), pz - (z0 + size));
    return dx * dx + dz * dz <= r * r;
}

// The cell's corner from its index: column index % columns, row index / columns (Town Portals' CellRect).
inline bool cell_corner(uint32_t index, uint32_t columns, double size, double* x0, double* z0) {
    if (!columns || columns > 4096) return false;  // Town Portals 2.0.4's bound (CellRect)
    *x0 = static_cast<double>(index % columns) * size;
    *z0 = static_cast<double>(index / columns) * size;
    return true;
}

// Whether a kept point holds the cell.
inline bool keeps_cell(const Point* p, uint32_t n, double x0, double z0, double size) {
    for (uint32_t i = 0; i < n; ++i)
        if ((p[i].parts & KILN_WORLD_AREA_CELLS) && cell_touches(x0, z0, size, p[i].x, p[i].z, p[i].radius)) return true;
    return false;
}

constexpr uint64_t kMaxSendStates = 64;  // Town Portals 2.0.4's bound (ReadSendWatch): more is another layout

// The send factor of player `slot` from the send states (data = `count` states of state_stride bytes, read in place: a
// state is over a megabyte): the factor when its state is in use; NaN when it has none.
inline float send_factor(const uint8_t* data, uint64_t count, uint32_t slot, const Layout& L) {
    if (!data || count > kMaxSendStates) return NAN;
    for (uint64_t i = 0; i < count; ++i) {
        const uint8_t* s = data + i * static_cast<uint64_t>(L.state_stride);
        // kiln-game-value: sigdb @world/ObserverList.send pins the in-use byte at the state's start (cmp byte [rax],0)
        if (s[0] == 0 || s[L.state_player] != slot) continue;
        float f = 0;
        std::memcpy(&f, s + L.state_factor, sizeof f);
        return f;
    }
    return NAN;
}
// Where that factor lies, to write it; null when the player has no send state in use.
inline uint8_t* send_factor_at(uint8_t* data, uint64_t count, uint32_t slot, const Layout& L) {
    if (!data || count > kMaxSendStates) return nullptr;
    for (uint64_t i = 0; i < count; ++i) {
        uint8_t* s = data + i * static_cast<uint64_t>(L.state_stride);
        // kiln-game-value: sigdb @world/ObserverList.send pins the in-use byte at the state's start (cmp byte [rax],0)
        if (s[0] != 0 && s[L.state_player] == slot) return s + L.state_factor;
    }
    return nullptr;
}
// Whether player `slot` has a send state in use (the player is in the game).
inline bool player_present(const uint8_t* data, uint64_t count, uint32_t slot, const Layout& L) {
    return !std::isnan(send_factor(data, count, slot, L));
}
// Town Portals 2.0.4 leaves the hot point to the game while the player's factor is under 1 (the game already sends
// that player less: its game cannot keep up). A factor that is not one (none, NaN) does not hold the point back.
inline bool send_shrunk(float factor) { return factor >= 0.05f && factor < 0.999f; }

// One of the game's send distances, read from the constant the observer list loads; 0 when it is not a distance.
inline float send_metres(const float* at) {
    float v = 0;
    if (at) std::memcpy(&v, at, sizeof(v));
    return v > 0 && v < 1e6f ? v : 0;  // kiln-game-value: not a game value: a plausibility bound on what was read
}

// ---- everything near, sent again (since 1.0) ----------------------------------------------------------------------
// Town Portals 2.0.14 (GreeneyeDS / Greeneye0, MIT; src/portal_travel.cpp RunResync): a player's send factor held at 0
// for a moment takes away everything that is not always sent; when the factor goes back, the game sends it all anew.

// kiln-game-value: not a game value: how long the factor is held, Town Portals 2.0.4's kResyncHoldMs
constexpr uint64_t kResendHoldMs = 300;
// kiln-game-value: not a game value: the game raises a 0 to its least factor (a tenth) each step; up to here the factor
// is still what was made of Kiln's 0, above it somebody else set another and it stays
constexpr float kResendOursMax = 0.15f;
constexpr uint32_t kResendSlots = 64;  // as many as a send state can name here

// A float that can be a send factor: outside this the captured offset is not the factor (Town Portals 2.0.4's bound).
// kiln-game-value: not a game value: Kiln's own plausibility bound of the float read
inline bool factor_readable(float f) { return f >= 0.05f && f <= 1.05f; }

// At most one resend per player slot. Any thread; step() runs once per game step before the game reads the factors.
class Resends {
public:
    // Starts one. True also while one already runs for the slot: that one sends everything anew when it ends, which is
    // after this call too. False: not a slot, or `factor` (as read now) is not a send factor.
    bool start(uint32_t slot, KilnOwner owner, float factor, uint64_t now) {
        if (slot >= kResendSlots) return false;
        std::lock_guard lock(mu_);
        One& r = slots_[slot];
        if (r.on) return true;
        if (!factor_readable(factor)) return false;
        r = One{true, false, false, owner, factor, now};
        count_.fetch_add(1, std::memory_order_release);
        return true;
    }
    // What to write over the factor read now (`current`: NaN when the player has no send state any more). NaN: nothing.
    float step(uint32_t slot, float current, uint64_t now) {
        if (slot >= kResendSlots) return NAN;
        std::lock_guard lock(mu_);
        One& r = slots_[slot];
        if (!r.on) return NAN;
        if (std::isnan(current)) {  // the player is gone, and their factor with them
            end(r);
            return NAN;
        }
        if (!r.begun && !r.ending) {  // the time runs from the first step that writes: a long step in between takes nothing off it
            r.begun = true;
            r.since = now;
            if (factor_readable(current)) r.saved = current;
        }
        if (!r.ending && now - r.since < kResendHoldMs) return 0.0f;
        const float back = r.begun && current <= kResendOursMax ? r.saved : NAN;
        end(r);
        return back;
    }
    // Its owner is gone: its resends give the factor back at the next step.
    void retire(KilnOwner owner) {
        std::lock_guard lock(mu_);
        for (One& r : slots_)
            if (r.on && r.owner == owner) r.ending = true;
    }
    // The hook goes off after a fault, so no step will end this one: it ends here. What to write over the factor read now
    // (`current`), NaN: nothing.
    float give_up(uint32_t slot, float current) {
        if (slot >= kResendSlots) return NAN;
        std::lock_guard lock(mu_);
        One& r = slots_[slot];
        if (!r.on) return NAN;
        end(r);
        return r.begun && current <= kResendOursMax ? r.saved : NAN;
    }
    // The factor a running resend will put back; NaN when none runs for the slot.
    float saved(uint32_t slot) const {
        if (slot >= kResendSlots) return NAN;
        std::lock_guard lock(mu_);
        return slots_[slot].on ? slots_[slot].saved : NAN;
    }
    bool any() const { return count_.load(std::memory_order_acquire) != 0; }  // no lock
    void clear() {  // the server world is gone, and the factors with it
        std::lock_guard lock(mu_);
        for (One& r : slots_) r = One{};
        count_.store(0, std::memory_order_release);
    }

private:
    struct One {
        bool on = false, ending = false, begun = false;  // begun: a step has written the 0
        KilnOwner owner = 0;
        float saved = 1.0f;
        uint64_t since = 0;
    };
    void end(One& r) {
        r.on = false;
        count_.fetch_sub(1, std::memory_order_release);
    }
    mutable std::mutex mu_;
    One slots_[kResendSlots];
    std::atomic<uint32_t> count_{0};
};

// One player's hot point (12 bytes at `point`): set to the point's whole metres unless the game set it this step. True
// when it was written.
inline bool set_hot_point(uint8_t* storage, const Layout& L, const Point& p) {
    uint8_t* base = storage + static_cast<uint64_t>(p.slot) * static_cast<uint64_t>(L.hot_stride);
    if (base[L.hot_set] != 0) return false;
    const int32_t x = static_cast<int32_t>(std::floor(p.x)), z = static_cast<int32_t>(std::floor(p.z));
    std::memcpy(base + L.hot_x, &x, sizeof x);
    std::memcpy(base + L.hot_z, &z, sizeof z);
    base[L.hot_set] = 1;  // kiln-game-value: not a game value: "set", as Town Portals 2.0.4 writes it (portal_travel.cpp point[8]=1)
    return true;
}

// One entry appended to the despawn check's list (data, *count, capacity: the list's own numbers) for a kept point:
// zeroed, the position written (the check compares positions only), the orientation's w and the scale 1 when their
// offsets are known (an identity transform, as Town Portals 2.0.4 writes it). False when the list is full.
inline bool append_creature_point(uint8_t* data, uint64_t* count, uint64_t capacity, const Layout& L, const Point& p) {
    if (!data || *count >= capacity) return false;
    uint8_t* e = data + *count * static_cast<uint64_t>(L.entry_stride);
    std::memset(e, 0, static_cast<size_t>(L.entry_stride));
    uint8_t* t = e + L.entry_transform;
    const int64_t xyz[3] = {to_fixed(p.x), to_fixed(p.y), to_fixed(p.z)};
    std::memcpy(t + L.tf_position, xyz, sizeof xyz);
    const float one = 1.0f;
    if (L.tf_w >= 0) std::memcpy(t + L.tf_w, &one, sizeof one);
    if (L.tf_scale >= 0)
        for (int k = 0; k < 3; ++k) std::memcpy(t + L.tf_scale + k * sizeof(float), &one, sizeof one);
    ++*count;
    return true;
}

}  // namespace kw_area
