// SPDX-License-Identifier: MIT
// kiln.world.travel's logic, with no game: who holds which grants, and what they do to the game's answer. travel.cpp puts
// this at the game's places; tests/travel_test.cpp runs it on the host.
#pragma once

#include <array>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <mutex>
#include <vector>

#include "services/kiln_world_travel.h"

namespace kw::travel {

// The answer bits of players.travelRefusal (the sigdb row's own comment): in the Shroud, falling, under water.
inline constexpr uint8_t kAnswerShroud = 1, kAnswerFalling = 2, kAnswerWater = 4;  // kiln-game-value: sigdb players/TravelRefusal (its own answer bits, which its pattern pins)

// keen::actor::StateFlag bits, by name on the running build (travel.cpp). 0: this build's types don't name it.
struct StateBits {
    uint64_t falling = 0, gliding = 0, water = 0, dead = 0, safe_zone = 0;
};

// The answer bits `grants` takes away from a character in `state`. A glide's falling refusal is the glide's grant, a
// fall's is the fall's.
inline uint8_t waived(uint32_t grants, uint64_t state, const StateBits& b) {
    uint8_t w = 0;
    if (grants & KILN_TRAVEL_FROM_SHROUD) w |= kAnswerShroud;
    if (grants & KILN_TRAVEL_UNDER_WATER) w |= kAnswerWater;
    const bool gliding = (state & b.gliding) != 0;
    if (grants & (gliding ? KILN_TRAVEL_WHILE_GLIDING : KILN_TRAVEL_WHILE_FALLING)) w |= kAnswerFalling;
    return w;
}

// Whether a travel may start for a character in `state` while another action runs (the game says no: a glide or a long
// fall is one).
inline bool may_start(uint32_t grants, uint64_t state, const StateBits& b) {
    if (state & b.gliding) return (grants & KILN_TRAVEL_WHILE_GLIDING) != 0;
    return (state & b.falling) != 0 && (grants & KILN_TRAVEL_WHILE_FALLING) != 0;
}

// What a travel would be refused for: the game's answer for this state, plus a glide and death, which the player system
// refuses on its own.
inline uint32_t refusals(uint8_t answer, uint64_t state, const StateBits& b) {
    uint32_t r = 0;
    if (answer & kAnswerShroud) r |= KILN_TRAVEL_REFUSED_SHROUD;
    if (answer & kAnswerFalling) r |= KILN_TRAVEL_REFUSED_FALLING;
    if (answer & kAnswerWater) r |= KILN_TRAVEL_REFUSED_WATER;
    if (state & b.gliding) r |= KILN_TRAVEL_REFUSED_GLIDING;
    if (state & b.dead) r |= KILN_TRAVEL_REFUSED_DEAD;
    return r;
}

// Why the game would not start a travel its own check let through: a glide and a long fall are actions of their own. 0: the
// character was busy with another.
inline uint32_t busy_refusal(uint64_t state, const StateBits& b) {
    if (state & b.gliding) return KILN_TRAVEL_REFUSED_GLIDING;
    return (state & b.falling) ? static_cast<uint32_t>(KILN_TRAVEL_REFUSED_FALLING) : 0u;
}

// `game` with what `grants` takes away. Nothing lifts death.
inline uint32_t with_grants(uint32_t game, uint32_t grants, uint64_t state, const StateBits& b) {
    uint32_t r = game;
    const uint8_t w = waived(grants, state, b);
    if (w & kAnswerShroud) r &= ~static_cast<uint32_t>(KILN_TRAVEL_REFUSED_SHROUD);
    if (w & kAnswerFalling) r &= ~static_cast<uint32_t>(KILN_TRAVEL_REFUSED_FALLING);
    if (w & kAnswerWater) r &= ~static_cast<uint32_t>(KILN_TRAVEL_REFUSED_WATER);
    if (grants & KILN_TRAVEL_WHILE_GLIDING) r &= ~static_cast<uint32_t>(KILN_TRAVEL_REFUSED_GLIDING);
    return r;
}

// Every owner's grants. Writers take the lock; the game's job threads read the published rows without one.
class Grants {
public:
    static constexpr size_t MaxPlayers = 64;  // the game seats 16; the rest is room for bot characters

    // entity 0 is nobody. false: no room for another player.
    bool set(uint64_t owner, uint32_t entity, uint32_t grants) {
        std::lock_guard lock(mu_);
        if (!put(rows_, owner, entity, grants)) return false;
        publish();
        return true;
    }
    void set_local(uint64_t owner, uint32_t grants) {
        std::lock_guard lock(mu_);
        put(local_rows_, owner, 1, grants);
        uint32_t all = 0;
        for (const Row& r : local_rows_) all |= r.grants;
        local_.store(all, std::memory_order_release);
    }
    void drop_owner(uint64_t owner) {
        std::lock_guard lock(mu_);
        std::erase_if(rows_, [&](const Row& r) { return r.owner == owner; });
        std::erase_if(local_rows_, [&](const Row& r) { return r.owner == owner; });
        uint32_t all = 0;
        for (const Row& r : local_rows_) all |= r.grants;
        local_.store(all, std::memory_order_release);
        publish();
    }
    // The server world stopped: its entity ids mean nothing in the next one. A client's local grants stay.
    void drop_world() {
        std::lock_guard lock(mu_);
        rows_.clear();
        publish();
    }

    // Any thread, no lock.
    uint32_t of(uint32_t entity) const {
        const uint32_t n = count_.load(std::memory_order_acquire);
        for (uint32_t i = 0; i < n; ++i) {
            const uint64_t v = published_[i].load(std::memory_order_acquire);
            if (static_cast<uint32_t>(v >> 32) == entity) return static_cast<uint32_t>(v);
        }
        return 0;
    }
    uint32_t local() const { return local_.load(std::memory_order_acquire); }
    bool any(uint32_t mask = ~0u) const {
        const uint32_t n = count_.load(std::memory_order_acquire);
        for (uint32_t i = 0; i < n; ++i)
            if (static_cast<uint32_t>(published_[i].load(std::memory_order_acquire)) & mask) return true;
        return (local() & mask) != 0;
    }

private:
    struct Row {
        uint64_t owner;
        uint32_t entity, grants;
    };
    bool put(std::vector<Row>& rows, uint64_t owner, uint32_t entity, uint32_t grants) {
        if (!entity) return false;
        bool player_known = false;
        for (size_t i = 0; i < rows.size(); ++i) {
            if (rows[i].entity != entity) continue;
            player_known = true;
            if (rows[i].owner != owner) continue;
            if (grants) rows[i].grants = grants;
            else rows.erase(rows.begin() + static_cast<std::ptrdiff_t>(i));
            return true;
        }
        if (!grants) return true;
        if (!player_known && players(rows) >= MaxPlayers) return false;
        rows.push_back({owner, entity, grants});
        return true;
    }
    static size_t players(const std::vector<Row>& rows) {
        size_t n = 0;
        for (size_t i = 0; i < rows.size(); ++i) {
            size_t j = 0;
            while (j < i && rows[j].entity != rows[i].entity) ++j;
            if (j == i) ++n;
        }
        return n;
    }
    void publish() {
        std::array<uint64_t, MaxPlayers> next{};
        uint32_t n = 0;
        for (const Row& r : rows_) {
            uint32_t i = 0;
            while (i < n && static_cast<uint32_t>(next[i] >> 32) != r.entity) ++i;
            if (i == n) next[n++] = static_cast<uint64_t>(r.entity) << 32;
            next[i] |= r.grants;
        }
        for (uint32_t i = 0; i < n; ++i) published_[i].store(next[i], std::memory_order_release);
        count_.store(n, std::memory_order_release);
    }

    std::mutex mu_;
    std::vector<Row> rows_, local_rows_;
    std::array<std::atomic<uint64_t>, MaxPlayers> published_{};
    std::atomic<uint32_t> count_{0}, local_{0};
};

// The switches are for a player on foot: whoever sits on a creature, on the ground or in the air, has none of them and
// gets the game's own answer.
inline uint32_t on_foot(const Grants& grants, uint32_t entity, bool rider) { return entity && !rider ? grants.of(entity) : 0; }

// The client's map asks the game's check for the local player on its main thread, and the player system asks it for
// every player on job threads: the local grants are applied to every call, and the player system's own place takes
// them back before it applies the player's. One of these per thread.
struct LastAnswer {
    uint8_t removed = 0;  // what the local grants took out of the last answer
    uint64_t state = 0;   // the state the game was asked about
    bool fresh = false;
};

// Right after the game's check: what the local player's map sees.
inline uint8_t answer_for_local(uint8_t game, uint32_t local, uint64_t state, const StateBits& b, LastAnswer& last) {
    const uint8_t w = waived(local, state, b);
    last = {static_cast<uint8_t>(game & w), state, true};
    return static_cast<uint8_t>(game & ~w);
}

// In the player system, for the player the call was about: `now` is what is in its answer byte (the game's answer after
// every hook on the check). Without a fresh LastAnswer the state is unknown and the byte stays as it is.
inline uint8_t answer_for_player(uint8_t now, uint32_t grants, const StateBits& b, LastAnswer& last) {
    if (!last.fresh) return now;
    last.fresh = false;
    return static_cast<uint8_t>((now | last.removed) & ~waived(grants, last.state, b));
}

}  // namespace kw::travel
