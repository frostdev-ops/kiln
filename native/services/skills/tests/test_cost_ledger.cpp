// SPDX-License-Identifier: MIT
// cost_ledger.h: skill unlock costs under a factor (PlayerRules.SkillCost). tests/run.sh.
#include <cstdio>

#include "cost_ledger.h"

using namespace kiln::skills::cost;

namespace {
int g_fail = 0;
void check(bool ok, const char* what) {
    if (!ok) {
        std::printf("FAIL %s\n", what);
        ++g_fail;
    }
}
}  // namespace

int main() {
    // prices
    check(paid(2, 1.0f) == 2 && paid(2, 2.0f) == 2 && paid(2, NAN) == 2, "factor 1 (or more, or NaN) is the game's price");
    check(paid(2, 0.0f) == 0 && paid(2, -1.0f) == 0, "factor 0 is free");
    check(paid(2, 0.5f) == 1 && paid(3, 0.5f) == 2 && paid(1, 0.5f) == 1, "half rounds up: a 1-point node still costs 1");
    check(paid(10, 0.3f) == 3 && paid(10, 0.25f) == 3, "a fraction rounds up");
    check(discount(2, 0.0f) == 2 && discount(1, 0.5f) == 0 && discount(4, 0.5f) == 2, "discount = price - paid");

    // a record
    Ledger l;
    l.taken(0xa, 2);  // free unlock of a 2-point node
    l.taken(0xb, 1);  // level 1 of a 3-level node at half of 2
    l.taken(0xb, 1);  // level 2
    check(l.total() == 4, "total");
    auto all = [](uint32_t) { return 99; };
    check(l.counted(all) == 4, "everything taken counts everything");
    check(l.counted([](uint32_t n) { return n == 0xa ? 1 : 0; }) == 2, "a node no longer taken counts nothing");
    check(l.counted([](uint32_t n) { return n == 0xb ? 1 : 1; }) == 3, "a node with fewer levels than the record counts its lowest ones");
    check(l.counted([](uint32_t n) { return n == 0xb ? -1 : 1; }) == 2, "a node left out (shadow nodes in the join check)");

    // unlearn one level, then undo (the game refunds nothing and sets the level again)
    check(l.given_back(0xb) == 1 && l.total() == 3, "unlearn takes the top level's discount");
    l.taken(0xb, 1);
    check(l.total() == 4, "undone unlearn");
    check(l.given_back(0xc) == 0, "a node with no record gives back nothing");
    check(l.given_back(0xa) == 2 && !l.has(0xa), "the last level gone: the node leaves the record");

    // flat rows, as saved and loaded again
    auto rows = l.rows();
    Ledger m;
    m.assign(rows.data(), rows.size());
    check(m.total() == l.total() && m.has(0xb) && m.nodes[0xb].size() == 2, "rows round trip");
    std::pair<uint32_t, uint16_t> bad[20];
    for (int i = 0; i < 20; ++i) bad[i] = {i == 0 ? 0u : 0xdu, 1};
    m.assign(bad, 20);
    check(!m.has(0) && m.nodes[0xd].size() == 16, "node 0 and levels past 16 are left out");
    m.clear();
    check(m.empty() && m.total() == 0, "clear (a respec, the join check's reset)");

    // Rows follow the node's levels (row i = level i + 1), so a record can't outgrow what is taken (review 31.33).
    {
        // A free 2-point node, then the tree was reset where the hooks did not see it (another world, a solo game): the
        // record still has the row. Taking the node again free must leave one row, not two (4 points off a 2-point node).
        Ledger r;
        r.taken(0xa, 2, 1);
        r.taken(0xa, 2, 1);  // level 1 again
        check(r.nodes[0xa].size() == 1 && r.total() == 2, "a level taken again replaces its stale row (no doubling)");
        check(r.counted([](uint32_t) { return 1; }) == 2, "and counts once");
        // level 1 free, level 2 taken where the hooks did not see it (the game's price), level 3 free: rows 2, 0, 1
        Ledger s;
        s.taken(0xb, 2, 1);
        s.taken(0xb, 1, 3);
        check(s.nodes[0xb].size() == 3 && s.nodes[0xb][0] == 2 && s.nodes[0xb][1] == 0 && s.nodes[0xb][2] == 1,
              "a level taken without the record counts at the game's price (0)");
        // unlearn back to level 2: level 3's row goes (1); then a drop to 0 the hooks did not see, and an unlearn of
        // the next level taken after it gives back nothing it did not record
        check(s.given_back(0xb, 2) == 1 && s.nodes[0xb].size() == 2, "an unlearn gives back the rows above the node's level");
        check(s.given_back(0xb, 0) == 2 && !s.has(0xb), "down to level 0: every row goes");
        // an unknown level (-1 / 0) keeps the old behaviour: append, pop the top
        Ledger u;
        u.taken(0xc, 1, 0);
        u.taken(0xc, 1, 0);
        check(u.nodes[0xc].size() == 2 && u.given_back(0xc, -1) == 1 && u.nodes[0xc].size() == 1, "unknown levels: append and pop");
        // levels past 16 are never kept
        Ledger m16;
        for (int lv = 1; lv <= 20; ++lv) m16.taken(0xd, 1, lv);
        check(m16.nodes[0xd].size() == 16, "at most 16 rows per node");
    }

    // the answer PointsSpent gives
    check(spent(10, 4, 0, 0) == 6, "game's sum less the record");
    check(spent(10, 4, 0, 2) == 4, "less a pending unlock's discount (the unlock check adds the node's full price)");
    check(spent(3, 4, 5, 0) == 0, "the record never takes it below 0");
    check(spent(3, 4, 5, 2) == -2, "the pending discount may: the cost check adds the full price back");
    check(spent(0, 0, 0, discount(2, 0.0f)) + 2 == 0, "a character with 0 points: a free 2-point node passes the check (0 <= 0)");
    check(spent(0, 0, 0, discount(2, 0.5f)) + 2 == 1, "and half of it is 1 point: refused with 0 points");
    check(spent(-1, 4, 0, 0) == -1, "the game's error answer stays");
    check(spent(10, 0, 3, 0) == 7, "a client's discount from the server");

    // the unlock check: spent + price <= total. 30 points, 30 spent: a free 2-point node passes, the game's price does not
    const int total = 30, game_spent = 30, price = 2;
    check(spent(game_spent, 0, 0, discount(price, 0.0f)) + price <= total, "free: the unlock check passes");
    check(!(spent(game_spent, 0, 0, discount(price, 1.0f)) + price <= total), "the game's price: refused as before");
    check(!(spent(game_spent, 0, 0, discount(price, 0.5f)) + price <= total), "half: 1 point more than the player has");

    // kiln#393: named point pool ledger
    {
        PoolLedger pl;
        pl.taken(0x101, 2, "utility", 2, 1);
        pl.taken(0x102, 3, "utility", 3, 1);
        pl.taken(0x102, 3, "craft", 3, 2);  // level 2 paid from a second pool
        check(pl.total_discount() == 8, "pool ledger sums game discounts across pools");
        check(pl.total_pool_spent("utility") == 5, "pool ledger tracks utility pool independently");
        check(pl.total_pool_spent("craft") == 3, "pool ledger tracks craft pool independently");
        check(pl.counted_pool_spent("utility", [](uint32_t n) { return n == 0x102 ? 1 : 1; }) == 5,
              "counted_pool_spent respects live levels");
        check(pl.counted_pool_spent("craft", [](uint32_t n) { return n == 0x102 ? 1 : 1; }) == 0,
              "level 2 not taken excludes craft payment");
        // unlearning level 2 refunds craft, keeping utility untouched
        const PoolPayment refunded = pl.given_back(0x102, 1);
        check(refunded.pool_id == "craft" && refunded.pool_paid == 3 && refunded.discount == 3,
              "unlearn refunds exact pool and game discount");
        check(pl.total_pool_spent("craft") == 0 && pl.total_pool_spent("utility") == 5,
              "remaining pool spent is exact after unlearn");
        // undo restores the exact pool payment
        pl.taken(0x102, refunded.discount, refunded.pool_id, refunded.pool_paid, 2);
        check(pl.total_pool_spent("craft") == 3 && pl.total_discount() == 8, "unlearn-undo restores pool row");
        // flat rows round-trip (saved & reloaded even after a pool mod is removed)
        const auto prows = pl.rows();
        PoolLedger pl2;
        pl2.assign(prows.data(), prows.size());
        check(pl2.total_discount() == 8 && pl2.total_pool_spent("utility") == 5 && pl2.total_pool_spent("craft") == 3,
              "pool ledger rows round-trip");
        // respec clears every pool
        pl2.clear();
        check(pl2.empty() && pl2.total_discount() == 0 && pl2.total_pool_spent("utility") == 0, "pool clear");

        // live current-price discounting: pool-paid levels discount by current tree price (never stale unlock-time
        // discount), preventing LoginCheck resets on price increases and phantom free vanilla points on price drops.
        PoolLedger live;
        live.taken(0x201, 2, "utility", 2, 1);  // level 1 paid from utility when price was 2
        live.taken(0x202, 4, "utility", 4, 2);  // level 1 vanilla filler (0, 0, ""), level 2 paid from utility at price 4
        auto all_lv = [](uint32_t) { return 2; };
        // price increased: 0x201 2->5, 0x202 4->6 -> discounts follow current prices (5 + 6 = 11), vanilla filler stays 0
        check(live.counted_discount(all_lv, [](uint32_t n) { return n == 0x201 ? 5 : 6; }) == 11,
              "pool counted_discount tracks price increases without losing vanilla filler 0");
        // price decreased: 0x201 2->1, 0x202 4->2 -> discounts shrink to 1 + 2 = 3 (no phantom free vanilla points!)
        check(live.counted_discount(all_lv, [](uint32_t n) { return n == 0x201 ? 1 : 2; }) == 3,
              "pool counted_discount tracks price decreases (no phantom vanilla points)");
        // price dropped to 0 -> discount is 0
        check(live.counted_discount(all_lv, [](uint32_t) { return 0; }) == 0,
              "pool counted_discount handles 0-cost nodes");
        // unreadable price (< 0) -> falls back to stored discount (2 + 4 = 6)
        check(live.counted_discount(all_lv, [](uint32_t) { return -1; }) == 6,
              "pool counted_discount falls back to stored discount when price unreadable");
        // pool spent always stays exact (what was actually charged to the pool: 2 + 4 = 6)
        check(live.counted_pool_spent("utility", all_lv) == 6,
              "pool spent stays exact across tree price changes");
    }

    if (g_fail) {
        std::printf("test_cost_ledger: %d failure(s)\n", g_fail);
        return 1;
    }
    std::printf("test_cost_ledger: all passed\n");
    return 0;
}
