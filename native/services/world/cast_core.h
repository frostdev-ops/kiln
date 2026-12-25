// SPDX-License-Identifier: MIT
// kiln.world.travel's casts, with no game: which player casts, for whom, toward where, and how each cast ends. cast.cpp
// puts this at the game's places; tests/cast_test.cpp runs it on the host. Not thread-safe: cast.cpp holds its lock.
#pragma once

#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <deque>
#include <vector>

#include "services/kiln_world_travel.h"

namespace kw::cast {

inline constexpr double kAskedLimitMs = 3000.0;   // the player system never took the request
inline constexpr double kCastLimitMs = 7000.0;    // a cast takes about 4 s: no Teleport by now, the game broke it off
inline constexpr double kLandedLimitMs = 10000.0; // the game never moved them
inline constexpr double kMovedMetres = 0.75;      // moved this far during the cast: they walked, jumped or dodged
inline constexpr size_t kMaxCasts = 64;           // the game seats 16; the rest is room for bot characters
inline constexpr size_t kKept = 32;               // finished casts that can still be read

// What the tick thread saw of a cast's player.
struct Seen {
    bool exists = false;
    bool dead = false;
    bool rider = false;
    bool teleport = false; // a Teleport component the game has not applied, not one Kiln's own teleport pushed
    bool held = false;       // the landing wait has it: the destination is loading, so nothing times out
    bool not_loaded = false; // the landing wait ran out and it stays
    uint8_t count = 0;     // TeleportCount
    bool has_position = false;
    KilnVec3 position{};
    int32_t health = -1;   // -1: unknown
};

// The player system's travel request: the fields of its input component Kiln writes to make a character cast, and the
// count the system compares with. Offsets the sites' own sigdb patterns pin.
inline constexpr size_t kInputTarget = 0x174;  // kiln-game-value: sigdb world/TravelGateRet (mov ebx, [input + 0x174])
inline constexpr size_t kInputType = 0x178;    // kiln-game-value: sigdb world/TravelStarted (movzx ecx, byte [input + 0x178])
inline constexpr size_t kInputCount = 0x17c;   // kiln-game-value: sigdb world/TravelAsk (cmp [input + 0x17c], eax)
inline constexpr size_t kControlCount = 0x54;  // kiln-game-value: sigdb world/TravelAsk (mov eax, [control + 0x54])
inline constexpr size_t kInputSaved = 12;      // kiln-game-value: not a game value: target, type and count, side by side

// One request written into one player's pass, to be taken out again before the pass leaves that player.
struct Injection {
    uint64_t id = 0;           // the cast; 0: nothing written
    uint8_t* input = nullptr;
    uint8_t* control = nullptr;
    uint8_t saved[kInputSaved]{};
    uint32_t consumed = 0;
    bool respect = false;      // the game's travel rules may refuse it
    bool started = false;      // the game started the travel action
    uint32_t refusal = 0;      // KILN_TRAVEL_REFUSED_* the gate answered
};

// Writes a travel request of `player` (their own entity as the target, so the game has a valid one) into the input, when
// the input carries no request of its own. `type`: keen::ecs::TeleporterType.Normal of the running game.
inline bool inject(uint8_t* input, uint8_t* control, uint32_t player, uint8_t type, Injection& out) {
    uint32_t consumed = 0, asked = 0;
    std::memcpy(&consumed, control + kControlCount, sizeof consumed);
    std::memcpy(&asked, input + kInputCount, sizeof asked);
    if (asked != consumed) return false;  // the player asked for a travel of their own this very step
    out = {};
    out.input = input;
    out.control = control;
    out.consumed = consumed;
    std::memcpy(out.saved, input + kInputTarget, kInputSaved);
    const uint32_t next = consumed + 1;
    std::memcpy(input + kInputTarget, &player, sizeof player);
    input[kInputType] = type;
    std::memcpy(input + kInputCount, &next, sizeof next);
    return true;
}

// Puts back what inject() found: the input's three fields and the consumed count, so no later step replays or misses a
// request.
inline void restore(const Injection& in) {
    std::memcpy(in.input + kInputTarget, in.saved, kInputSaved);
    std::memcpy(in.control + kControlCount, &in.consumed, sizeof in.consumed);
}

struct Cast {
    KilnTravelCast rec{};
    uint64_t owner = 0;   // who asked (0: the game's own)
    float yaw = 0;
    uint32_t ask = 0;     // KILN_CAST_* request flags
    uint32_t stop = 0;    // a cancel waiting for the landing: KILN_CAST_END_*
    double asked = 0, started = 0, landed = 0;
    int32_t health = -1;       // at the start; filled by the first look
    bool has_from = false;
    uint8_t count = 0;    // TeleportCount when the landing was seen
    bool moved = false, hit = false;
};

// What cast.cpp writes into the game's Teleport component at the landing.
struct Landing {
    bool cancel = false;  // mark it applied: the game removes it without moving
    bool move = false;    // write target (and yaw and ground search, as asked)
    KilnVec3 target{};
    bool face = false;
    float yaw = 0;
    bool find_ground = false;
    bool own = false;     // a cast asked for here: its Teleport names no target entity
};

class Book {
public:
    // A request. KILN_OK with *out the new cast's id. KILN_ERR_UNAVAILABLE: the player casts already (*out: that one)
    // or the book is full (*out 0).
    KilnResult ask(uint64_t owner, const KilnTravelCastRequest& r, double now, uint64_t* out) {
        *out = 0;
        Cast* running = of(r.player);
        if (running && !(r.flags & KILN_CAST_REPLACE)) {
            *out = running->rec.id;
            return KILN_ERR_UNAVAILABLE;
        }
        if (!running && live_.size() >= kMaxCasts) return KILN_ERR_UNAVAILABLE;
        Cast c;
        c.rec.size = sizeof(KilnTravelCast);
        c.rec.player = r.player;
        c.rec.id = ++last_id_;
        c.rec.state = KILN_CAST_WAITING;
        c.rec.flags = KILN_CAST_F_HAS_TARGET;
        c.rec.target = r.target;
        c.owner = owner;
        c.yaw = r.yaw_deg;
        c.ask = r.flags;
        c.asked = now;
        if (running) {
            if (running->rec.state != KILN_CAST_WAITING) {
                // the game's action runs on: the new cast takes it over, with what was seen of it so far
                c.rec.state = running->rec.state;
                c.rec.from = running->rec.from;
                c.has_from = running->has_from;
                c.started = running->started;
                c.landed = running->landed;
                c.count = running->count;
                c.health = running->health;
                c.moved = running->moved;
                c.hit = running->hit;
                c.rec.flags |= KILN_CAST_F_CHANGED;
            }
            end(running->rec.id, KILN_CAST_END_BY_MOD);
        }
        *out = c.rec.id;
        live_.push_back(c);
        if (c.rec.state != KILN_CAST_WAITING) report(live_.back());
        return KILN_OK;
    }

    // The game's player system took a travel request that was not ours: the player travels on their own, so a cast
    // that was asked for or runs for them is over. watched: keep the game's cast in the book.
    void game_started(uint32_t player, double now, bool watched) {
        if (!player) return;
        if (const Cast* c = running(player))
            end(c->rec.id, c->rec.state == KILN_CAST_WAITING ? KILN_CAST_END_REFUSED : KILN_CAST_END_INTERRUPTED);
        if (!watched || live_.size() >= kMaxCasts) return;
        Cast c;
        c.rec.size = sizeof(KilnTravelCast);
        c.rec.id = ++last_id_;
        c.rec.player = player;
        c.rec.flags = KILN_CAST_F_FROM_GAME;
        c.rec.state = KILN_CAST_CASTING;
        c.asked = c.started = now;
        live_.push_back(c);
        report(live_.back());
    }

    // The player system's pass with our request in it is over.
    void passed(uint64_t id, bool taken, uint32_t refusal, double now) {
        Cast* c = edit(id);
        if (!c || c->rec.state != KILN_CAST_WAITING) return;
        if (!taken) {
            c->rec.refusal = refusal;
            end(id, KILN_CAST_END_REFUSED);
            return;
        }
        c->rec.state = KILN_CAST_CASTING;
        c->started = now;
        report(*c);
    }

    // Casts the game's check let through and the game did not start, whose end is not reported yet: explain() says why
    // before anybody reads it.
    std::vector<KilnTravelCast> unexplained() const {
        std::vector<KilnTravelCast> out;
        for (const KilnTravelCast& r : reports_)
            if (r.end == KILN_CAST_END_REFUSED && !r.refusal) out.push_back(r);
        return out;
    }
    void explain(uint64_t id, uint32_t refusal) {
        for (KilnTravelCast& r : reports_)
            if (r.id == id && r.end == KILN_CAST_END_REFUSED) r.refusal = refusal;
        for (KilnTravelCast& r : done_)
            if (r.id == id && r.end == KILN_CAST_END_REFUSED) r.refusal = refusal;
    }

    // The waiting cast of a player, to put into the player system's pass.
    const Cast* waiting(uint32_t player) const {
        for (const Cast& c : live_)
            if (c.rec.player == player && c.rec.state == KILN_CAST_WAITING) return &c;
        return nullptr;
    }
    bool has_waiting() const {
        return std::any_of(live_.begin(), live_.end(), [](const Cast& c) { return c.rec.state == KILN_CAST_WAITING; });
    }

    // One tick's look at a running cast. True: it just came to its landing; after the watchers, take landing(id).
    bool observe(uint64_t id, const Seen& s, double now) {
        Cast* c = edit(id);
        if (!c) return false;
        const uint32_t state = c->rec.state;
        if (!s.exists) return end(id, c->stop ? c->stop : uint32_t(KILN_CAST_END_LEFT)), false;
        if (s.dead) return end(id, KILN_CAST_END_DIED), false;
        if (state == KILN_CAST_WAITING) {
            if (now - c->asked > kAskedLimitMs) end(id, KILN_CAST_END_REFUSED);
            else if (s.rider && !(c->rec.flags & KILN_CAST_F_FROM_GAME)) end(id, KILN_CAST_END_MOUNTED);
            return false;
        }
        if (state == KILN_CAST_CASTING) {
            if (s.has_position && !c->has_from) {  // the first look: where they stood, and how healthy
                c->rec.from = s.position;
                c->has_from = true;
            }
            if (c->health < 0) c->health = s.health;
            if (s.has_position && c->has_from && distance(s.position, c->rec.from) > kMovedMetres) c->moved = true;
            if (c->health >= 0 && s.health >= 0 && s.health < c->health) c->hit = true;
            if (s.rider && !(c->rec.flags & KILN_CAST_F_FROM_GAME) && !c->stop) c->stop = KILN_CAST_END_MOUNTED;
            if (s.teleport) {
                c->rec.state = KILN_CAST_LANDING;
                c->landed = now;
                c->count = s.count;
                return true;
            }
            if (now - c->started > kCastLimitMs)
                end(id, c->stop    ? c->stop
                        : c->hit   ? uint32_t(KILN_CAST_END_HIT)
                        : c->moved ? uint32_t(KILN_CAST_END_MOVED)
                                   : uint32_t(KILN_CAST_END_INTERRUPTED));
            return false;
        }
        // LANDING
        if (s.held) {
            c->landed = now;  // the wait has its own limit
            // on a creature while the destination loads: a rider gets no cast, their seat would take them back
            if (s.rider && !(c->rec.flags & KILN_CAST_F_FROM_GAME) && !c->stop) c->stop = KILN_CAST_END_MOUNTED;
        }
        if (s.count != c->count) {  // moved: a cancel that came after the landing was written is too late
            c->rec.state = KILN_CAST_ARRIVED;
            report(*c);
            finish(id);
        } else if ((c->stop || s.not_loaded) && !s.teleport) {
            end(id, c->stop ? c->stop : uint32_t(KILN_CAST_END_NOT_LOADED));
        } else if (now - c->landed > kLandedLimitMs) {
            end(id, c->stop ? c->stop : uint32_t(KILN_CAST_END_INTERRUPTED));
        }
        return false;
    }

    // The landing's report to the watchers: after observe() returned true. Their set_target and cancel count for
    // what landing() returns.
    void announce_landing(uint64_t id, const KilnVec3* game_target) {
        Cast* c = edit(id);
        if (!c || c->rec.state != KILN_CAST_LANDING) return;
        if (!(c->rec.flags & KILN_CAST_F_HAS_TARGET) && game_target) {
            c->rec.target = *game_target;
            c->rec.flags |= KILN_CAST_F_HAS_TARGET;
        }
        report(*c);
    }

    Landing landing(uint64_t id) const {
        Landing out;
        const Cast* c = find(id);
        if (!c || c->rec.state != KILN_CAST_LANDING) return out;
        if (c->stop) {
            out.cancel = true;
            return out;
        }
        out.own = !(c->rec.flags & KILN_CAST_F_FROM_GAME);
        out.move = out.own || (c->rec.flags & KILN_CAST_F_CHANGED) != 0;
        out.target = c->rec.target;
        out.face = out.own && (c->ask & KILN_CAST_FACE_YAW);
        out.yaw = c->yaw;
        out.find_ground = (c->ask & KILN_CAST_FIND_GROUND) != 0;
        return out;
    }

    KilnResult set_target(uint64_t id, const KilnVec3& target) {
        Cast* c = edit(id);
        if (!c) return KILN_ERR_NOT_FOUND;
        c->rec.target = target;
        c->rec.flags |= KILN_CAST_F_HAS_TARGET | KILN_CAST_F_CHANGED;
        return KILN_OK;
    }

    KilnResult cancel(uint64_t id) {
        Cast* c = edit(id);
        if (!c) return KILN_ERR_NOT_FOUND;
        if (c->rec.state == KILN_CAST_WAITING) end(id, KILN_CAST_END_BY_MOD);
        else if (!c->stop) c->stop = KILN_CAST_END_BY_MOD;
        return KILN_OK;
    }

    // An owner unloads: its casts are cancelled (a running one at its landing).
    void drop_owner(uint64_t owner) {
        std::vector<uint64_t> ids;
        for (const Cast& c : live_)
            if (c.owner == owner && owner) ids.push_back(c.rec.id);
        for (uint64_t id : ids) cancel(id);
        for (Cast& c : live_)
            if (c.owner == owner && owner) c.owner = 0;
    }

    void stop_world() {
        while (!live_.empty()) end(live_.front().rec.id, KILN_CAST_END_STOPPED);
    }

    const Cast* find(uint64_t id) const {
        for (const Cast& c : live_)
            if (c.rec.id == id) return &c;
        return nullptr;
    }
    bool read(uint64_t id, KilnTravelCast* out) const {
        if (const Cast* c = find(id)) return *out = c->rec, true;
        for (const KilnTravelCast& r : done_)
            if (r.id == id) return *out = r, true;
        return false;
    }
    const Cast* running(uint32_t player) const {
        for (const Cast& c : live_)
            if (c.rec.player == player) return &c;
        return nullptr;
    }
    std::vector<uint64_t> ids() const {
        std::vector<uint64_t> out;
        out.reserve(live_.size());
        for (const Cast& c : live_) out.push_back(c.rec.id);
        return out;
    }
    bool empty() const { return live_.empty(); }
    bool has_reports() const { return !reports_.empty(); }
    // The reports since the last take, oldest first. One written before the first look gets `from` from the cast.
    std::vector<KilnTravelCast> take_reports() {
        std::vector<KilnTravelCast> out(reports_.begin(), reports_.end());
        reports_.clear();
        for (KilnTravelCast& r : out)
            if (const Cast* c = find(r.id); c && c->has_from) r.from = c->rec.from;
        return out;
    }

private:
    static double distance(const KilnVec3& a, const KilnVec3& b) {
        const double x = a.x - b.x, y = a.y - b.y, z = a.z - b.z;
        return std::sqrt(x * x + y * y + z * z);
    }
    Cast* edit(uint64_t id) { return const_cast<Cast*>(static_cast<const Book*>(this)->find(id)); }
    Cast* of(uint32_t player) { return const_cast<Cast*>(running(player)); }
    void report(const Cast& c) { reports_.push_back(c.rec); }
    void finish(uint64_t id) {
        auto it = std::find_if(live_.begin(), live_.end(), [&](const Cast& c) { return c.rec.id == id; });
        if (it == live_.end()) return;
        done_.push_back(it->rec);
        if (done_.size() > kKept) done_.pop_front();
        live_.erase(it);
    }
    void end(uint64_t id, uint32_t why) {
        Cast* c = edit(id);
        if (!c) return;
        c->rec.state = KILN_CAST_CANCELED;
        c->rec.end = why;
        report(*c);
        finish(id);
    }

    std::vector<Cast> live_;
    std::deque<KilnTravelCast> done_, reports_;
    uint64_t last_id_ = 0;
};

}  // namespace kw::cast
