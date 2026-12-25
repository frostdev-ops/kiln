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
    Stay         // the time ran out: the entity stays where it is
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
    Verdict at_apply(uint32_t entity, const Spot& spot, bool rule, double now) {
        std::lock_guard lock(mu_);
        Hold* h = find(entity);
        if (h && (h->gone || (h->state == State::Armed && now > h->expires))) {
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

    // Tick thread, once a step. pending(entity): the game still has a teleport of it to apply. ready(spot): the
    // destination is loaded now. Neither is called under the lock.
    template <class Pending, class ReadyFn>
    void step(double now, Pending&& pending, ReadyFn&& ready) {
        std::vector<Hold> seen;
        {
            std::lock_guard lock(mu_);
            seen = holds_;
        }
        for (Hold& s : seen) {
            if (s.state == State::Armed || s.gone) continue;
            const bool still = pending(s.entity);
            const bool loaded = still && s.state == State::Waiting && now - s.since < s.wait_ms && ready(s.spot);
            std::lock_guard lock(mu_);
            Hold* h = find(s.entity);
            if (!h || h->serial != s.serial || h->gone || h->state == State::Armed) continue;
            if (!still) {
                h->gone = true;
                h->expires = now + (h->state == State::Stay ? kStayReadableMs : 0.0);
                continue;
            }
            if (h->state != State::Waiting) continue;
            if (now - h->since >= h->wait_ms) {
                h->state = h->land_anyway ? State::LandAnyway : State::Stay;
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
    }

    // What this entity's hold is doing, for whoever armed it. false: there is none.
    bool state(uint32_t entity, State* out) const {
        std::lock_guard lock(mu_);
        for (const Hold& h : holds_)
            if (h.entity == entity) {
                if (out) *out = h.state;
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

}  // namespace kw::wait
