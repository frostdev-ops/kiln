// SPDX-License-Identifier: MIT
// Values a hold can keep inside the game's own step (playerState's stamina, mana, velocity, outside-world countdown,
// pending fall damage and root motion scale): which range each player has for each, where the game's jobs read it without
// a lock, and which places in the step need their hook. Pure logic, no game access: step_holds.cpp is the game side; the binder tests
// (tests/gate_players_test.cpp) run this on the host under the real Gate core.
#pragma once
#include <array>
#include <atomic>
#include <bit>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <limits>
#include <map>
#include <mutex>
#include <utility>

#include "kiln_api.h"

namespace kiln::stepholds {

inline constexpr uint32_t kPlayers = 16;  // player entity ids are 1..16, on both sides
inline constexpr uint32_t kSlots = 16;    // room for the next fields

// The fields, in the order the link and the binder use. A new one goes at the end.
enum Field : uint32_t {
    kStamina = 0,
    kMana = 1,
    kVelocityX = 2,
    kVelocityY = 3,
    kVelocityZ = 4,
    kOutsideCountdown = 5,
    kPendingFallDamage = 6,
    kRootMotionScaleX = 7,
    kRootMotionScaleY = 8,
    kRootMotionScaleZ = 9,
    kFields = 10,
};
static_assert(kFields <= kSlots);
inline constexpr std::array<const char*, kFields> kFieldNames = {
    "attributes.stamina", "attributes.mana", "velocity.x", "velocity.y", "velocity.z", "outsideCountdown", "pendingFallDamage",
    "rootMotionScale.x", "rootMotionScale.y", "rootMotionScale.z"};

// The places in the game's step. A place is hooked only while some player has a range on one of its fields.
enum Place : uint32_t { kActions = 0, kMotion = 1, kZone = 2, kFall = 3, kAnimation = 4, kPlaces = 5 };
constexpr Place place_of(uint32_t field) {
    return field <= kMana                 ? kActions
         : field <= kVelocityZ            ? kMotion
         : field == kOutsideCountdown     ? kZone
         : field == kPendingFallDamage    ? kFall
                                          : kAnimation;
}

// What the holds of one field compose to: the value stays within [lo, hi]
struct Range {
    float lo = -std::numeric_limits<float>::infinity();
    float hi = std::numeric_limits<float>::infinity();
};
inline double clamp(const Range& r, double v) { return v < r.lo ? r.lo : v > r.hi ? r.hi : v; }

// An attribute's new value: within the range, never above its own maximum, never below 0; whole numbers, as the turn's
// write of a hold makes them (kiln.combat takes an int32)
inline int32_t attribute_value(int32_t current, int32_t maximum, const Range& r) {
    double v = clamp(r, static_cast<double>(current));
    if (v > maximum) v = maximum;
    if (!(v > 0)) return 0;
    return static_cast<int32_t>(v);
}

// The ranges by player entity: written under Holds' lock, read by the game's jobs without one
class Table {
public:
    Table() { clear(); }
    bool get(KilnEntity e, uint32_t field, Range* out) const {
        if (!e || e > kPlayers || field >= kSlots) return false;
        const uint64_t v = v_[e - 1][field].load(std::memory_order_relaxed);
        if (v == kNone) return false;
        out->lo = std::bit_cast<float>(static_cast<uint32_t>(v));
        out->hi = std::bit_cast<float>(static_cast<uint32_t>(v >> 32));
        return true;
    }
    static uint64_t pack(const Range& r) {
        return (static_cast<uint64_t>(std::bit_cast<uint32_t>(r.hi)) << 32) | std::bit_cast<uint32_t>(r.lo);
    }
    void set(KilnEntity e, uint32_t field, uint64_t packed) {
        if (e && e <= kPlayers && field < kSlots) v_[e - 1][field].store(packed, std::memory_order_relaxed);
    }
    void clear() {
        for (auto& p : v_)
            for (auto& f : p) f.store(kNone, std::memory_order_relaxed);
    }
    static constexpr uint64_t kNone = ~uint64_t{0};  // two NaN bit patterns: never a range

private:
    std::array<std::array<std::atomic<uint64_t>, kSlots>, kPlayers> v_;
};

struct Env {
    void* user = nullptr;
    // the player entity a character plays now (0: not in game)
    KilnEntity (*entity_of)(void* user, uint64_t a, uint64_t b) = nullptr;
    // the character on e is dead: nothing is held on it until it lives again
    bool (*dead)(void* user, KilnEntity e) = nullptr;
    // bit (1 << Place): that place has a range to apply now; called when the set changes, under Holds' lock. Answers which
    // of them work (their hooks are in); null: all of them
    uint32_t (*places)(void* user, uint32_t wanted) = nullptr;
};

// One process's ranges. The server's are kept by character (they stand while the character is away or dead and apply to
// whatever entity it plays), a joined client's by its own player's entity, as the server told it.
class Holds {
public:
    void set_env(const Env& env) {
        std::lock_guard lock(mu_);
        env_ = env;
    }
    // the Gate's composed holds of a field (KILN_GATE_BIND_ARM / DISARM). False: the field's place does not work now, and
    // nothing of the hold is kept (the next arm tries the place again)
    bool arm(uint64_t a, uint64_t b, uint32_t field, const Range& r) {
        if (field >= kFields) return false;
        std::lock_guard lock(mu_);
        Character& c = rules_[{a, b}];
        c.range[field] = r;
        c.mask |= 1u << field;
        publish_locked();
        if (wants(place_of(field))) return true;
        disarm_locked(a, b, field);
        return false;
    }
    void disarm(uint64_t a, uint64_t b, uint32_t field) {
        if (field >= kFields) return;
        std::lock_guard lock(mu_);
        disarm_locked(a, b, field);
    }
    // every server step: a character that left, joined, died or came back
    void publish() {
        if (!server_rules_.load(std::memory_order_acquire)) return;  // nobody holds anything
        std::lock_guard lock(mu_);
        publish_locked();
    }
    // the server world ended: the Gate dropped every hold without a DISARM
    void world_end() {
        std::lock_guard lock(mu_);
        rules_.clear();
        publish_locked();
    }
    // a joined client: the whole of what the server holds on this player (mask 0: nothing)
    void client_set(KilnEntity e, uint32_t mask, const Range* ranges) {
        std::lock_guard lock(mu_);
        mask &= (1u << kFields) - 1;
        if (!e || e > kPlayers) mask = 0;
        // one store a slot: a job that reads while this runs sees the old range or the new one, never a gap
        for (uint32_t p = 1; p <= kPlayers; ++p)
            for (uint32_t f = 0; f < kFields; ++f)
                client_.set(p, f, p == e && (mask & (1u << f)) ? Table::pack(ranges[f]) : Table::kNone);
        client_mask_ = mask;
        places_locked();
    }
    void client_clear() { client_set(0, 0, nullptr); }
    // a place that worked and does not any more: nothing is held there, and a new hold is refused until the set changes
    void lost(Place p) {
        std::lock_guard lock(mu_);
        working_.fetch_and(~(1u << p), std::memory_order_relaxed);
    }

    // ---- any thread, no lock ----
    bool get(KilnEntity e, uint32_t field, Range* out) const { return server_.get(e, field, out) || client_.get(e, field, out); }
    bool active() const { return working_.load(std::memory_order_relaxed) != 0; }
    // some player has a range at that place, and the place works
    bool wants(Place p) const { return (working_.load(std::memory_order_relaxed) & (1u << p)) != 0; }

    // the server's ranges on entity e now (ranges: kFields of them); the mask of fields that have one
    uint32_t server_ranges(KilnEntity e, Range* ranges) const {
        uint32_t mask = 0;
        for (uint32_t f = 0; f < kFields; ++f)
            if (server_.get(e, f, &ranges[f])) mask |= 1u << f;
        return mask;
    }
    bool server_any() const { return server_any_.load(std::memory_order_relaxed); }

private:
    struct Character {
        std::array<Range, kFields> range{};
        uint32_t mask = 0;
    };
    void disarm_locked(uint64_t a, uint64_t b, uint32_t field) {
        const auto it = rules_.find({a, b});
        if (it == rules_.end()) return;
        it->second.mask &= ~(1u << field);
        if (!it->second.mask) rules_.erase(it);
        publish_locked();
    }
    void publish_locked() {
        server_rules_.store(!rules_.empty(), std::memory_order_release);
        std::array<std::array<uint64_t, kFields>, kPlayers> next;
        for (auto& p : next) p.fill(Table::kNone);
        bool any = false;
        for (const auto& [key, c] : rules_) {
            const KilnEntity e = env_.entity_of ? env_.entity_of(env_.user, key.first, key.second) : 0;
            if (!e || e > kPlayers || (env_.dead && env_.dead(env_.user, e))) continue;
            for (uint32_t f = 0; f < kFields; ++f)
                if (c.mask & (1u << f)) next[e - 1][f] = Table::pack(c.range[f]), any = true;
        }
        for (uint32_t p = 0; p < kPlayers; ++p)
            for (uint32_t f = 0; f < kFields; ++f) server_.set(p + 1, f, next[p][f]);
        server_any_.store(any, std::memory_order_relaxed);
        places_locked();
    }
    void places_locked() {
        uint32_t wanted = 0;
        for (uint32_t f = 0; f < kFields; ++f) {
            if (client_mask_ & (1u << f)) wanted |= 1u << place_of(f);
            for (const auto& [key, c] : rules_)
                if (c.mask & (1u << f)) wanted |= 1u << place_of(f);
        }
        if (wanted == asked_) return;  // a place that failed is tried again when the set changes, never at each step
        asked_ = wanted;
        // the ranges are there before the first hook runs, and gone from the readers' view before the last one goes
        working_.store(wanted, std::memory_order_relaxed);
        if (env_.places) working_.store(env_.places(env_.user, wanted) & wanted, std::memory_order_relaxed);
    }

    std::mutex mu_;  // writers only
    Env env_;
    std::map<std::pair<uint64_t, uint64_t>, Character> rules_;
    Table server_, client_;
    uint32_t client_mask_ = 0;
    uint32_t asked_ = 0;  // the places asked of env_.places last
    std::atomic<uint32_t> working_{0};
    std::atomic<bool> server_rules_{false};
    std::atomic<bool> server_any_{false};
};

// ---- the root motion scale ------------------------------------------------------------------------------------------
// The game's keen::RootMotionScaleConfig. Not enabled: an animation moves the body as it was made
struct MotionScale {
    uint8_t enabled = 0;
    std::array<float, 3> value{};
    double axis(uint32_t i) const { return enabled ? value[i] : 1.0; }
    bool same(const MotionScale& o) const {  // to the bit
        return enabled == o.enabled && std::memcmp(value.data(), o.value.data(), sizeof value) == 0;
    }
};
using ScaleHolds = std::array<const Range*, 3>;  // an axis nothing holds: null

// The held number stands in the game's place only while the game's own readers of it run: it is lent there right before them
// and the game's number is put back by the last one. One world's players, by entity. A player is lent to while nothing else
// touches its component; its readers can run at the same time as each other. No lock, no allocation.
class ScaleLoans {
public:
    static constexpr uint32_t kReaders = 2;
    // Before the readers, for each player that has something held or is in out(). `now`: what the place has. True: write
    // *put there. A loan that was not given back (a reader did not run for this player) is taken back first.
    bool lend(KilnEntity e, const MotionScale& now, const ScaleHolds& holds, MotionScale* put) {
        if (!e || e > kPlayers) return false;
        Player& p = players_[e - 1];
        const MotionScale game = game_number(e, now);
        MotionScale want{1, {}};
        bool change = false;
        for (uint32_t i = 0; i < 3; ++i) {
            const auto have = static_cast<float>(game.axis(i));
            want.value[i] = holds[i] && !std::isnan(have) ? static_cast<float>(clamp(*holds[i], have)) : have;
            change = change || std::memcmp(&want.value[i], &have, sizeof have) != 0;
        }
        if (change) {
            p.game = game;
            p.lent = want;
            p.reading.store(kReaders, std::memory_order_relaxed);
            out_.fetch_or(bit(e), std::memory_order_release);
        } else {
            out_.fetch_and(~bit(e), std::memory_order_release);
        }
        *put = change ? want : game;
        return !put->same(now);
    }
    // One of the readers is done with the player. True: it was the last one, and *put (the game's own number) goes back
    bool read(KilnEntity e, const MotionScale& now, MotionScale* put) {
        if (!(out() & bit(e)) || players_[e - 1].reading.fetch_sub(1, std::memory_order_acq_rel) != 1) return false;
        *put = game_number(e, now);
        out_.fetch_and(~bit(e), std::memory_order_release);
        return !put->same(now);
    }
    // The game's own number where the place has `now`: the one kept aside while the held one stands there. Anything else
    // there is the game's: it wrote one since, or the entity number is another player's by now
    MotionScale game_number(KilnEntity e, const MotionScale& now) const {
        return (out() & bit(e)) && now.same(players_[e - 1].lent) ? players_[e - 1].game : now;
    }
    // the players whose place has the held number, bit (entity - 1)
    uint32_t out() const { return out_.load(std::memory_order_acquire); }
    static uint32_t bit(KilnEntity e) { return e && e <= kPlayers ? 1u << (e - 1) : 0; }

private:
    struct Player {
        MotionScale game, lent;
        std::atomic<uint32_t> reading{0};
    };
    std::array<Player, kPlayers> players_;
    std::atomic<uint32_t> out_{0};
};

}  // namespace kiln::stepholds
