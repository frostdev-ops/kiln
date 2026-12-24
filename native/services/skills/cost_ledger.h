// SPDX-License-Identifier: MIT
// kiln.skills: what skill unlocks cost under a factor (PlayerRules.SkillCost, mod API 0.2.30), as pure logic (no game,
// no Windows): host-tested by tests/test_cost_ledger.cpp, used by shadow.cpp's hooks.
//
// The game derives a character's spent points from what is unlocked (PointsSpent: every taken node at its price). A
// player who unlocks under a factor pays less, so each level taken while a factor (or an earlier record) applies is kept
// here with its discount (the game's price minus what was paid). PointsSpent then answers the game's sum minus the
// discounts of what is still taken: the points count what was paid, so ending the factor later never leaves anyone over
// budget, and a respec (which pays the spent sum) refunds what was paid, not the game's price.
#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <string>
#include <unordered_map>
#include <utility>
#include <vector>

namespace kiln::skills::cost {

// What one level of a node of price `cost` is paid under factor `f`: the game's price at 1 (or NaN, or more), nothing
// at 0, else the price times the factor (to a thousandth) rounded up (half of a 1-point node is still 1 point).
inline uint16_t paid(uint16_t cost, float f) {
    if (!(f < 1.0f)) return cost;
    if (f <= 0.0f) return 0;
    // the factor in thousandths (a float's 0.3 is 0.30000001: 10 points at "0.3" are 3, not 4)
    const double fd = std::round(static_cast<double>(f) * 1000.0) / 1000.0;
    const double p = std::ceil(static_cast<double>(cost) * fd - 1e-9);
    return p >= cost ? cost : static_cast<uint16_t>(p);
}

inline uint16_t discount(uint16_t cost, float f) { return static_cast<uint16_t>(cost - paid(cost, f)); }

// One player's record: per node, the discount of each level taken while the record was kept, lowest level first.
struct Ledger {
    std::unordered_map<uint32_t, std::vector<uint16_t>> nodes;

    bool empty() const { return nodes.empty(); }
    bool has(uint32_t node) const { return nodes.count(node) != 0; }

    static constexpr size_t kMaxRows = 16;  // no node has more levels (the game keeps a level in 3 bits)

    // A level of `node` was taken, with this discount (0 too: it keeps the levels in line for a later unlearn).
    // `level`: the node's level now, this one included (>= 1). The rows are a row per level, lowest first, so they are
    // fitted to the levels below it first: rows above them go (a reset or an unlearn the hooks never saw: another world,
    // a solo game), and levels taken without the record (Kiln's own unlock, another world) get 0, the game's price. A
    // level of 0 or less: not known, the row is appended.
    void taken(uint32_t node, uint16_t d, int level = 0) {
        auto& ds = nodes[node];
        if (level >= 1) ds.resize(std::min(static_cast<size_t>(level - 1), kMaxRows - 1), 0);
        if (ds.size() < kMaxRows) ds.push_back(d);
    }

    // `node` was unlearned. `level`: its level now (>= 0): the rows above it go, and their discounts are returned. A
    // negative level: not known, the top row goes. 0 when the node had no rows here.
    uint16_t given_back(uint32_t node, int level = -1) {
        auto it = nodes.find(node);
        if (it == nodes.end() || it->second.empty()) return 0;
        auto& ds = it->second;
        const size_t keep = level >= 0 ? std::min(static_cast<size_t>(level), ds.size()) : ds.size() - 1;
        uint32_t d = 0;
        for (size_t i = keep; i < ds.size(); ++i) d += ds[i];
        ds.resize(keep);
        if (ds.empty()) nodes.erase(it);
        return static_cast<uint16_t>(std::min<uint32_t>(d, 0xffff));
    }

    void clear() { nodes.clear(); }

    // The points the record takes off now. `level(node)` answers how many levels of the node are taken now (any number
    // >= 1 for "taken" when the caller cannot tell levels; 0 = not taken; a negative number leaves the node out).
    template <class LevelFn>
    int64_t counted(LevelFn&& level) const {
        int64_t sum = 0;
        for (const auto& [node, ds] : nodes) {
            const int64_t l = level(node);
            if (l <= 0) continue;
            const size_t n = std::min<size_t>(ds.size(), static_cast<size_t>(l));
            for (size_t i = 0; i < n; ++i) sum += ds[i];
        }
        return sum;
    }

    // Every discount, as if every node were taken (what a client is told).
    int64_t total() const {
        int64_t sum = 0;
        for (const auto& [node, ds] : nodes)
            for (uint16_t d : ds) sum += d;
        return sum;
    }

    // Flat form (the ABI's KilnSkillsPaid rows): one (node, discount) per level, in level order per node.
    std::vector<std::pair<uint32_t, uint16_t>> rows() const {
        std::vector<std::pair<uint32_t, uint16_t>> out;
        for (const auto& [node, ds] : nodes)
            for (uint16_t d : ds) out.emplace_back(node, d);
        return out;
    }

    // Replaces the record with `rows` (node 0 and more than 16 levels of one node are left out: no node has more).
    void assign(const std::pair<uint32_t, uint16_t>* rows, size_t n) {
        nodes.clear();
        for (size_t i = 0; i < n; ++i) {
            if (!rows[i].first) continue;
            auto& ds = nodes[rows[i].first];
            if (ds.size() < 16) ds.push_back(rows[i].second);
        }
    }
};

// What PointsSpent answers for a player: the game's sum less the record (never below 0), less a pending unlock's
// discount. Only the pending part may take it below 0: the unlock's cost check adds the node's full price back
// (`spent + price <= points`, compared unsigned, S 0xbbdcc), so the sum it compares is what is paid, never negative. A
// character with 0 points can take a free node.
inline int32_t spent(int32_t game, int64_t counted, int64_t fixed, int64_t pending) {
    if (game < 0) return game;  // the game's own error answer stays
    int64_t r = static_cast<int64_t>(game) - counted - fixed;
    if (r < 0) r = 0;
    return static_cast<int32_t>(r - pending);
}

// ---- named point pools (1.0, kiln#393) ----
// One level of a node paid from a named point pool: the game-point discount kept off PointsSpent, the pool id that paid
// for this level, and how many points were charged to that pool. Keeping game_discount per level ensures:
//   - vanilla PointsSpent ignores pool-paid levels (unlock, join check, respec);
//   - unlearning refunds the exact pool and amount originally paid (even if the node's pool later changed);
//   - removing the pool mod later keeps the game-point discount in LoginCheck so players never lose their learned tree.
struct PoolPayment {
    uint16_t discount = 0;
    uint16_t pool_paid = 0;
    std::string pool_id;
};

struct PoolFlatRow {
    uint32_t node = 0;
    uint16_t discount = 0;
    uint16_t pool_paid = 0;
    std::string pool_id;
};

struct PoolLedger {
    std::unordered_map<uint32_t, std::vector<PoolPayment>> nodes;
    static constexpr size_t kMaxRows = 16;

    bool empty() const { return nodes.empty(); }
    bool has(uint32_t node) const { return nodes.count(node) != 0; }

    void taken(uint32_t node, uint16_t game_discount, const std::string& pool_id, uint16_t pool_paid, int level = 0) {
        auto& rows = nodes[node];
        if (level >= 1) rows.resize(std::min(static_cast<size_t>(level - 1), kMaxRows - 1));
        if (rows.size() < kMaxRows) rows.push_back(PoolPayment{game_discount, pool_paid, pool_id});
    }

    // Pops levels above `level` (>= 0), or the top level when `level < 0`. Returns the popped payment summary
    // (for unlearn-undo when a single level was popped, pool_id is the top level's pool).
    PoolPayment given_back(uint32_t node, int level = -1) {
        auto it = nodes.find(node);
        if (it == nodes.end() || it->second.empty()) return {};
        auto& rows = it->second;
        const size_t keep = level >= 0 ? std::min(static_cast<size_t>(level), rows.size()) : rows.size() - 1;
        PoolPayment out{};
        uint32_t d_sum = 0, p_sum = 0;
        for (size_t i = keep; i < rows.size(); ++i) {
            d_sum += rows[i].discount;
            p_sum += rows[i].pool_paid;
            if (!rows[i].pool_id.empty()) out.pool_id = rows[i].pool_id;
        }
        out.discount = static_cast<uint16_t>(std::min<uint32_t>(d_sum, 0xffffu));
        out.pool_paid = static_cast<uint16_t>(std::min<uint32_t>(p_sum, 0xffffu));
        rows.resize(keep);
        if (rows.empty()) nodes.erase(it);
        return out;
    }

    void clear() { nodes.clear(); }

    template <class LevelFn>
    int64_t counted_discount(LevelFn&& level) const {
        return counted_discount(std::forward<LevelFn>(level), [](uint32_t) -> int32_t { return -1; });
    }

    // Live game-point discount for PointsSpent: for any level paid from a named pool (non-empty pool_id),
    // the player paid 0 vanilla skill points for that level, so discount by the node's current tree price
    // when readable (>= 0) rather than the historical unlock-time discount. This prevents both LoginCheck
    // tree resets when a node's price rises (or reverts on mod removal) and phantom free vanilla points
    // when a node's price drops. Levels without a pool_id (vanilla filler rows) use their stored discount.
    template <class LevelFn, class PriceFn>
    int64_t counted_discount(LevelFn&& level, PriceFn&& current_price) const {
        int64_t sum = 0;
        for (const auto& [node, rows] : nodes) {
            const int64_t l = level(node);
            if (l <= 0) continue;
            const size_t n = std::min<size_t>(rows.size(), static_cast<size_t>(l));
            int32_t cur = -2;  // -2 = unread, -1 = unreadable, >= 0 = current tree price
            for (size_t i = 0; i < n; ++i) {
                if (!rows[i].pool_id.empty()) {
                    if (cur == -2) cur = current_price(node);
                    sum += cur >= 0 ? static_cast<int64_t>(cur) : static_cast<int64_t>(rows[i].discount);
                } else {
                    sum += rows[i].discount;
                }
            }
        }
        return sum;
    }

    template <class LevelFn>
    int64_t counted_pool_spent(const std::string& pool_id, LevelFn&& level) const {
        if (pool_id.empty()) return 0;
        int64_t sum = 0;
        for (const auto& [node, rows] : nodes) {
            const int64_t l = level(node);
            if (l <= 0) continue;
            const size_t n = std::min<size_t>(rows.size(), static_cast<size_t>(l));
            for (size_t i = 0; i < n; ++i)
                if (rows[i].pool_id == pool_id) sum += rows[i].pool_paid;
        }
        return sum;
    }

    int64_t total_discount() const {
        int64_t sum = 0;
        for (const auto& [node, rows] : nodes)
            for (const auto& r : rows) sum += r.discount;
        return sum;
    }

    int64_t total_pool_spent(const std::string& pool_id) const {
        if (pool_id.empty()) return 0;
        int64_t sum = 0;
        for (const auto& [node, rows] : nodes)
            for (const auto& r : rows)
                if (r.pool_id == pool_id) sum += r.pool_paid;
        return sum;
    }

    std::vector<PoolFlatRow> rows() const {
        std::vector<PoolFlatRow> out;
        for (const auto& [node, list] : nodes)
            for (const auto& r : list) out.push_back(PoolFlatRow{node, r.discount, r.pool_paid, r.pool_id});
        return out;
    }

    void assign(const PoolFlatRow* in, size_t n) {
        nodes.clear();
        for (size_t i = 0; i < n; ++i) {
            if (!in[i].node) continue;
            auto& list = nodes[in[i].node];
            if (list.size() < kMaxRows) list.push_back(PoolPayment{in[i].discount, in[i].pool_paid, in[i].pool_id});
        }
    }
};

}  // namespace kiln::skills::cost
