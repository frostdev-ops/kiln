// SPDX-License-Identifier: MIT
// kiln.world.travel: a traveller is put down only where the destination is loaded. The table of who is waiting and for
// what, without the game, so that the host tests run it (tests/wait_test.cpp). wait.cpp has the game's side.
#pragma once

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <mutex>
#include <vector>

namespace kw::wait {

enum class Source : uint8_t { Rule, Kiln, Cast };  // who asked: a player's travel rules, Kiln's own teleport, a cast
enum class State : uint8_t {
    Armed,       // asked for; the game has no pending teleport of this entity yet
    Waiting,     // the game wants to move it and is passed over each step
    Released,    // the destination is loaded: the game moves it
    LandAnyway,  // the time ran out and the caller chose to go on
    Stay         // the time ran out, or the wait was broken off: the entity stays where it is
};
// What the game's apply step does with one pending traveller.
enum class Verdict : uint8_t { Pass, Skip, Abandon };

inline constexpr uint32_t kDefaultWaitMs = 10000, kMaxWaitMs = 60000;
inline constexpr uint8_t kReadyReadings = 2;  // steps in a row the destination has to be loaded
inline constexpr double kOtherPlace = 32.0;   // metres: further than this from the last reading is another destination
// kiln-game-value: not a game value: how long "it stayed" can still be read after the game dropped the teleport
inline constexpr double kStayReadableMs = 5000;

struct Spot {
    double x = 0, y = 0, z = 0;  // metres
};

struct Hold {
    uint32_t entity = 0;
    uint32_t serial = 0;
    Source source = Source::Rule;
    State state = State::Armed;
    bool land_anyway = false;
    bool gone = false;  // the game has no pending teleport for it any more
    bool broken = false;  // Stay: not the time, the traveller died or got on a creature
    uint8_t ready = 0;
    uint32_t wait_ms = kDefaultWaitMs;
    double expires = 0;  // Armed: until when it counts; gone: until when it is still readable
    double since = 0;    // Waiting: when the game first wanted to move it
    Spot spot;
};

class Holds {
public:
    static constexpr size_t Max = 64;

    // Any thread. The next pending teleport of this entity waits (arm_ms: how long that may take to come). false: no
    // entity, or the table is full. A hold that is already waiting is left as it is.
    bool arm(uint32_t entity, Source source, uint32_t wait_ms, bool land_anyway, double arm_ms, double now) {
        if (!entity) return false;
        std::lock_guard lock(mu_);
        Hold* h = find(entity);
        if (h && !h->gone && h->state == State::Waiting) return true;
        if (!h) {
            if (holds_.size() >= Max) return false;
            h = &holds_.emplace_back();
        }
        *h = {};
        h->entity = entity;
        h->serial = ++serial_;
        h->source = source;
        h->wait_ms = bounded(wait_ms);
        h->land_anyway = land_anyway;
        h->expires = now + arm_ms;
        count_.store(static_cast<uint32_t>(holds_.size()), std::memory_order_release);
        return true;
    }
    // Takes an arm back that nothing has used (a cast that ended, a request that failed). A traveller already being
    // held stays held: the game has its teleport by then.
    void disarm(uint32_t entity, Source source) {
        std::lock_guard lock(mu_);
        std::erase_if(holds_, [&](const Hold& h) { return h.entity == entity && h.source == source && h.state == State::Armed; });
        count_.store(static_cast<uint32_t>(holds_.size()), std::memory_order_release);
    }
    // Drops this source's hold of the entity, whatever it was doing (its request is over).
    void forget(uint32_t entity, Source source) {
        std::lock_guard lock(mu_);
        std::erase_if(holds_, [&](const Hold& h) { return h.entity == entity && h.source == source; });
        count_.store(static_cast<uint32_t>(holds_.size()), std::memory_order_release);
    }

    // Job thread, for every pending traveller the game is about to move. rule: this entity's travel rules say to wait.
    // rider: it sits on a creature. A rider's teleport does not start to wait; one that waits already goes on waiting.
    Verdict at_apply(uint32_t entity, const Spot& spot, bool rule, double now, bool rider = false) {
        std::lock_guard lock(mu_);
        Hold* h = find(entity);
        if (rider) rule = false;
        if (h && (h->gone || (h->state == State::Armed && (rider || now > h->expires)))) {
            holds_.erase(holds_.begin() + (h - holds_.data()));
            h = nullptr;
        }
        if (!h) {
            if (!rule || !entity || holds_.size() >= Max) {
                count_.store(static_cast<uint32_t>(holds_.size()), std::memory_order_release);
                return Verdict::Pass;  // nobody asked (or no room): the game as it is
            }
            h = &holds_.emplace_back();
            h->entity = entity;
            h->serial = ++serial_;
            start(*h, spot, now);
            count_.store(static_cast<uint32_t>(holds_.size()), std::memory_order_release);
            return Verdict::Skip;
        }
        switch (h->state) {
            case State::Armed: start(*h, spot, now); return Verdict::Skip;
            case State::Waiting:
                if (apart(spot, h->spot)) h->ready = 0;
                h->spot = spot;
                return Verdict::Skip;
            case State::Released:
            case State::LandAnyway:
                if (!apart(spot, h->spot)) return Verdict::Pass;
                start(*h, spot, now);
                return Verdict::Skip;
            case State::Stay:
                if (!apart(spot, h->spot)) return Verdict::Abandon;
                start(*h, spot, now);
                return Verdict::Skip;
        }
        return Verdict::Pass;
    }

    // Tick thread, once a step. pending(entity): the game still has a teleport of it to apply. over(entity, source): it
    // no longer travels (it died, or got on a creature), so it stays. ready(spot): the destination is loaded now. None is
    // called under the lock. Returns who stays from now on: the caller takes their teleport out of the game.
    template <class Pending, class OverFn, class ReadyFn>
    std::vector<uint32_t> step(double now, Pending&& pending, OverFn&& over, ReadyFn&& ready) {
        std::vector<uint32_t> stay;
        std::vector<Hold> seen;
        {
            std::lock_guard lock(mu_);
            seen = holds_;
        }
        for (Hold& s : seen) {
            if (s.state == State::Armed || s.gone) continue;
            const bool still = pending(s.entity);
            const bool broken = still && s.state == State::Waiting && over(s.entity, s.source);
            const bool loaded = still && !broken && s.state == State::Waiting && now - s.since < s.wait_ms && ready(s.spot);
            std::lock_guard lock(mu_);
            Hold* h = find(s.entity);
            if (!h || h->serial != s.serial || h->gone || h->state == State::Armed) continue;
            if (!still) {
                h->gone = true;
                h->expires = now + (h->state == State::Stay ? kStayReadableMs : 0.0);
                continue;
            }
            if (h->state != State::Waiting) continue;
            if (broken || now - h->since >= h->wait_ms) {
                h->broken = broken;
                h->state = h->land_anyway && !broken ? State::LandAnyway : State::Stay;
                if (h->state == State::Stay) stay.push_back(h->entity);
                continue;
            }
            h->ready = loaded && !apart(s.spot, h->spot) ? static_cast<uint8_t>(h->ready + 1) : 0;
            if (h->ready >= kReadyReadings) h->state = State::Released;
        }
        std::lock_guard lock(mu_);
        std::erase_if(holds_, [&](const Hold& h) {
            return (h.gone && now >= h.expires) || (h.state == State::Armed && now > h.expires);
        });
        count_.store(static_cast<uint32_t>(holds_.size()), std::memory_order_release);
        return stay;
    }

    // What this entity's hold is doing, for whoever armed it. false: there is none. broken: see Hold.
    bool state(uint32_t entity, State* out, bool* broken = nullptr) const {
        std::lock_guard lock(mu_);
        for (const Hold& h : holds_)
            if (h.entity == entity) {
                if (out) *out = h.state;
                if (broken) *broken = h.broken;
                return true;
            }
        return false;
    }
    // Asked for or being held: the caller's own time limit does not run.
    bool holding(uint32_t entity) const {
        State s{};
        return state(entity, &s) && (s == State::Armed || s == State::Waiting);
    }
    // Any thread, no lock: whether anything is in the table at all.
    bool any() const { return count_.load(std::memory_order_acquire) != 0; }
    size_t size() const { return count_.load(std::memory_order_acquire); }
    void clear() {
        std::lock_guard lock(mu_);
        holds_.clear();
        count_.store(0, std::memory_order_release);
    }

private:
    static uint32_t bounded(uint32_t wait_ms) { return wait_ms ? std::min(wait_ms, kMaxWaitMs) : kDefaultWaitMs; }
    static bool apart(const Spot& a, const Spot& b) {
        const double dx = a.x - b.x, dy = a.y - b.y, dz = a.z - b.z;
        return !(dx * dx + dy * dy + dz * dz <= kOtherPlace * kOtherPlace);
    }
    static void start(Hold& h, const Spot& spot, double now) {
        h.state = State::Waiting;
        h.since = now;
        h.spot = spot;
        h.ready = 0;
        h.broken = false;
    }
    Hold* find(uint32_t entity) {
        for (Hold& h : holds_)
            if (h.entity == entity) return &h;
        return nullptr;
    }

    mutable std::mutex mu_;
    std::vector<Hold> holds_;
    std::atomic<uint32_t> count_{0};
    uint32_t serial_ = 0;
};

// Who started a travel a moment ago. A travel rule holds only these: the game uses the same teleport to bring a player
// back after death, from outside the world and out of rock, and none of those may wait or be dropped. Any thread.
class Travellers {
public:
    static constexpr size_t Max = 64;

    void started(uint32_t entity, double now) {
        if (!entity) return;
        std::lock_guard lock(mu_);
        std::erase_if(all_, [&](const One& o) { return o.entity == entity || now - o.since > kLastMs; });
        if (all_.size() < Max) all_.push_back({entity, now});
        count_.store(static_cast<uint32_t>(all_.size()), std::memory_order_release);
    }
    bool travels(uint32_t entity, double now) const {
        if (!any()) return false;
        std::lock_guard lock(mu_);
        return std::any_of(all_.begin(), all_.end(), [&](const One& o) { return o.entity == entity && now - o.since <= kLastMs; });
    }
    // Tick thread, once a step. dead(entity): a travel ends with the traveller's life. Not called under the lock.
    template <class DeadFn>
    void step(double now, DeadFn&& dead) {
        if (!any()) return;
        std::vector<One> seen;
        {
            std::lock_guard lock(mu_);
            seen = all_;
        }
        for (const One& s : seen) {
            if (now - s.since <= kLastMs && !dead(s.entity)) continue;
            std::lock_guard lock(mu_);
            std::erase_if(all_, [&](const One& o) { return o.entity == s.entity && o.since == s.since; });
            count_.store(static_cast<uint32_t>(all_.size()), std::memory_order_release);
        }
    }
    bool any() const { return count_.load(std::memory_order_acquire) != 0; }
    void clear() {
        std::lock_guard lock(mu_);
        all_.clear();
        count_.store(0, std::memory_order_release);
    }

    // kiln-game-value: not a game value: the travel action's own few seconds and some room (cast_core.h kCastLimitMs)
    static constexpr double kLastMs = 7000;

private:
    struct One {
        uint32_t entity;
        double since;
    };
    mutable std::mutex mu_;
    std::vector<One> all_;
    std::atomic<uint32_t> count_{0};
};

}  // namespace kw::wait
