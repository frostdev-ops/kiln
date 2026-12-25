// SPDX-License-Identifier: MIT
// kiln.skills: a tree that costs more than its character has skill points gives back one level at a time instead of being
// reset whole (trim_afford.h). A made-up tree of five game nodes:
//
//   R (root) -> A (3 levels) -> B -> C
//   R -> D
#include <algorithm>
#include <cstdio>
#include <functional>
#include <map>
#include <optional>
#include <string>
#include <vector>

#include "trim_afford.h"

using namespace kiln::skills;

namespace {
int failures = 0;
void check(bool ok, const std::string& what) {
    std::printf("  %s %s\n", ok ? "ok  " : "FAIL", what.c_str());
    if (!ok) ++failures;
}
constexpr uint32_t R = 0x10, A = 0x20, B = 0x30, C = 0x40, D = 0x50;

repair::Graph tree() {
    auto node = [](uint32_t id, uint8_t type, uint8_t max, uint32_t index, std::vector<uint32_t> links) {
        RepairNode n;
        n.id = id, n.type = type, n.max_level = max, n.index = index, n.links = std::move(links);
        return n;
    };
    return repair::make_graph({node(R, kRoot, 0, 0, {A, D}), node(A, kAttribute, 3, 1, {R, B}), node(B, kPassive, 0, 2, {A, C}),
                               node(C, kPassive, 0, 3, {B}), node(D, kPassive, 0, 4, {R})});
}

// A at level 3 (the low bits are the game's own), B, C, D, in the order they were learned
trim::List full() {
    trim::List l;
    l.ids[0] = A, l.levels[0] = (3 << 5) | 5;
    l.ids[1] = B, l.levels[1] = 1 << 5;
    l.ids[2] = C, l.levels[2] = 1 << 5;
    l.ids[3] = D, l.levels[3] = 1 << 5;
    return l;
}

// what the login guard asks: would the game's walk leave a learned node behind?
auto strands_of(const repair::Graph& g) {
    return [&g](const trim::List& l) { return !repair::plan(g, l.ids, l.levels, trim::kSlots).strip.empty(); };
}

// one step, as the login guard takes it; `lost(list)`: how many Kiln nodes the list would leave hanging
template <class SpentWith, class Lost>
std::optional<trim::Step> pick(const repair::Graph& g, const trim::List& l, const SpentWith& spent, const Lost& lost, int& walks) {
    return trim::next_step(
        g, l,
        [&](const trim::List& x) {
            ++walks;
            return trim::Loose{repair::plan(g, x.ids, x.levels, trim::kSlots).strip, lost(x)};
        },
        [&](const trim::List& x) { return std::optional<int>(spent(x)); });
}

struct Prices {
    int a = 2, b = 3, c = 1, d = 1;  // A is per level
    int operator()(const trim::List& l) const {
        int sum = 0;
        for (int i = 0; i < trim::kSlots; ++i) {
            if (l.ids[i] == A) sum += a * (l.levels[i] >> 5);
            if (l.ids[i] == B) sum += b;
            if (l.ids[i] == C) sum += c;
            if (l.ids[i] == D) sum += d;
        }
        return sum;
    }
};

const auto no_kiln = [](const trim::List&) { return 0; };

// rounds as the login guard runs them, against a game that accepts `budget` points; the number of rounds, -1: no step left
int run(const repair::Graph& g, trim::List& l, const Prices& price, int budget) {
    for (int round = 0; round < 100; ++round) {
        if (price(l) <= budget) return round;
        int walks = 0;
        const auto step = pick(g, l, price, no_kiln, walks);
        if (!step) return -1;
        trim::apply(l, *step);
        if (strands_of(g)(l)) return -2;
    }
    return -3;
}

void test_order() {
    const repair::Graph g = tree();
    // C is the farthest, then B; D and A are one step from the root, D learned later
    check(trim::order(g, full()) == std::vector<int>{2, 1, 3, 0}, "order: farthest first, then last learned");
    trim::List l = full();
    l.levels[0] = 5, l.ids[4] = 0x999, l.levels[4] = 1 << 5;
    check(trim::order(g, l) == std::vector<int>{2, 1, 3}, "order: not a node without a level, nor one the tree doesn't know");
    const trim::Step cut = trim::less(g, full(), 0);
    check(!cut.remove && cut.byte == ((2 << 5) | 5), "less: a level cut keeps the byte's low bits");
    l = full();
    l.levels[0] = (1 << 5) | 5;
    check(trim::less(g, l, 0).remove && trim::less(g, l, 1).remove, "less: at its last level, or without levels, it leaves the list");
}

void test_step() {
    const repair::Graph g = tree();
    int walks = 0;
    Prices p;
    p.c = 0;  // the farthest node costs nothing: giving it back would help nobody. B holds it, so D
    auto s = pick(g, full(), p, no_kiln, walks);
    check(s && s->slot == 3 && s->remove, "step: the first that lowers the game's sum and holds nothing");
    p.d = 0, p.a = 0;  // only B costs, and C (free) hangs on it
    s = pick(g, full(), p, no_kiln, walks);
    check(s && s->slot == 2 && s->remove, "step: nothing lowers it: what hangs on the dear node");
    s = trim::next_step(
        g, full(), [](const trim::List&) { return trim::Loose{}; }, [](const trim::List&) { return std::optional<int>(); });
    check(!s, "step: the game can't say what is spent: none");
    int asked = 0;
    s = trim::next_step(
        g, full(), [](const trim::List&) { return trim::Loose{}; }, [&](const trim::List&) { return ++asked < 3 ? std::optional<int>(5) : std::nullopt; });
    check(!s && asked == 3, "step: nor once it stops saying it");
    trim::List none;
    check(!pick(g, none, Prices{}, no_kiln, walks), "step: an empty list: none");
    p.b = 0;
    check(!pick(g, full(), p, no_kiln, walks), "step: a tree that costs nothing: none");
}

void test_rounds() {
    const repair::Graph g = tree();
    const Prices p;  // full(): 6 + 3 + 1 + 1 = 11
    trim::List l = full();
    check(run(g, l, p, 11) == 0, "rounds: a tree that fits is left alone");
    l = full();
    check(run(g, l, p, 10) == 1 && l.ids[2] == 0 && l.ids[1] == B && l.ids[3] == D && l.levels[0] == full().levels[0],
          "rounds: one point over: only the farthest node goes");
    l = full();
    check(run(g, l, p, 6) == 3 && l.ids[2] == 0 && l.ids[1] == 0 && l.ids[3] == 0 && (l.levels[0] >> 5) == 3,
          "rounds: five over: C, then B (C is gone), then D; A keeps its levels");
    l = full();
    check(run(g, l, p, 3) == 5 && l.ids[0] == A && (l.levels[0] >> 5) == 1, "rounds: then a level of A at a time");
    l = full();
    check(run(g, l, p, 0) == 6 && l.ids[0] == 0, "rounds: no points at all: everything goes, and it ends");
}

void test_sessions() {
    trim::Sessions s;
    trim::List l = full();
    bool fresh = false;
    trim::Session& one = s.open(0x1000, l, &fresh);
    check(fresh && one.before == l && one.levels_given() == 0, "session: the first round keeps a copy of the list");
    trim::Step cut{0, (2 << 5) | 5, false};
    one.take(cut);
    trim::apply(l, cut);
    check(one.after == l && one.levels_given() == 1, "session: it follows what the round left");
    trim::Session& two = s.open(0x1000, l, &fresh);
    check(!fresh && two.levels_given() == 1, "session: the next round of the same list goes on");
    trim::Step gone{2, 0, true};
    two.take(gone);
    trim::apply(l, gone);
    check(!s.close(0x1000, full()), "session: a list the rounds didn't leave is not theirs");
    bool again = false;
    trim::Session& three = s.open(0x1000, l, &again);
    check(again && three.before == l, "session: it was dropped: a new one starts from the list as it is");
    three.take(trim::Step{3, 0, true});
    trim::apply(l, trim::Step{3, 0, true});
    const auto done = s.close(0x1000, l);
    check(done && done->levels_given() == 1 && !s.close(0x1000, l), "session: closed once, by the check that passes");
    trim::Sessions t;
    trim::List m = full();
    trim::Session& k = t.open(0x2000, m, &fresh);
    k.take(cut);
    trim::apply(m, cut);
    k.take(gone);
    trim::apply(m, gone);
    const auto given = k.given();
    check(given.size() == 2 && given[0].first == A && given[0].second == (1 << 5) && given[1].first == C && given[1].second == (1 << 5),
          "session: what was given back, per node, as strip records say it (levels in the top bits)");
    k.kiln = {{0x1b, 2}};
    check(k.levels_given() == 4 && k.given().size() == 3 && k.given()[2] == std::pair<uint32_t, uint8_t>{0x1b, 2 << 5},
          "session: a Kiln node that went with the node that held it is named too");
    check(trim::copy_text(full()) == "0x00000020 3\n0x00000030 1\n0x00000040 1\n0x00000050 1\n", "copy: a line per learned node, id and level");
}

// ---- trees where nothing that can go by itself lowers the sum ----
repair::Graph links(std::vector<RepairNode> nodes, const std::vector<std::pair<uint32_t, uint32_t>>& pairs) {
    for (size_t i = 0; i < nodes.size(); ++i) nodes[i].index = static_cast<uint32_t>(i);
    for (const auto& [a, b] : pairs)
        for (RepairNode& n : nodes) {
            if (n.id == a) n.links.push_back(b);
            if (n.id == b) n.links.push_back(a);
        }
    return repair::make_graph(std::move(nodes));
}
RepairNode one(uint32_t id, uint8_t max = 0) {
    RepairNode n;
    n.id = id, n.type = id == R ? kRoot : max ? kAttribute : kPassive, n.max_level = max;
    return n;
}
trim::List learned(const std::vector<std::pair<uint32_t, int>>& nodes) {
    trim::List l;
    for (size_t i = 0; i < nodes.size(); ++i) l.ids[i] = nodes[i].first, l.levels[i] = static_cast<uint8_t>(nodes[i].second << 5);
    return l;
}
int level(const trim::List& l, uint32_t id) {
    for (int i = 0; i < trim::kSlots; ++i)
        if (l.ids[i] == id) return l.levels[i] >> 5;
    return 0;
}
using Spent = std::function<int(const trim::List&)>;
// what each level of a node costs, first level first; a node that isn't here is free
Spent priced(std::map<uint32_t, std::vector<int>> cost) {
    return [cost = std::move(cost)](const trim::List& l) {
        int sum = 0;
        for (const auto& [id, c] : cost)
            for (int k = 0; k < level(l, id) && k < static_cast<int>(c.size()); ++k) sum += c[static_cast<size_t>(k)];
        return sum;
    };
}
struct Ran {
    int rounds = 0;
    bool stuck = false;     // no step left, and still over the points: the game would reset the whole tree
    int walks = 0;          // how often "what would be left hanging" was asked
    int most = 0;           // the most in one round
    std::vector<uint32_t> kiln_lost;  // Kiln nodes that went with the game node that held them
};
// `kiln`: game node -> the Kiln node that hangs on it
Ran fit(const repair::Graph& g, trim::List& l, const Spent& spent, int budget, const std::map<uint32_t, uint32_t>& kiln = {}) {
    Ran r;
    std::map<uint32_t, uint32_t> held = kiln;
    while (spent(l) > budget && r.rounds < 3000) {
        int walks = 0;
        const auto lost = [&](const trim::List& x) {
            int n = 0;
            for (const auto& [on, id] : held) n += level(x, on) == 0;
            return n;
        };
        const auto step = pick(g, l, spent, lost, walks);
        r.walks += walks, r.most = std::max(r.most, walks);
        if (!step) {
            r.stuck = true;
            break;
        }
        trim::apply(l, *step);
        ++r.rounds;
        std::erase_if(held, [&](const auto& h) {
            if (level(l, h.first)) return false;
            r.kiln_lost.push_back(h.second);
            return true;
        });
        if (strands_of(g)(l)) check(false, "a round left a node hanging");
    }
    return r;
}

void test_held() {
    constexpr uint32_t F = 0x60, X1 = 0x70, X2 = 0x80, X3 = 0x90;
    {
        // R -> D (3 points) -> F (free, three levels)
        const repair::Graph g = links({one(R), one(D), one(F, 3)}, {{R, D}, {D, F}});
        trim::List l = learned({{D, 1}, {F, 3}});
        const Ran r = fit(g, l, priced({{D, {3}}}), 0);
        check(!r.stuck && r.rounds == 4 && !level(l, D) && !level(l, F),
              "held: a free node with levels on a dear one: it gives its levels back, then the dear one goes");
    }
    {
        // the same dear node with a free one on it, and a free chain that has nothing to do with it
        const repair::Graph g = links({one(R), one(D), one(F), one(X1), one(X2), one(X3)}, {{R, D}, {D, F}, {R, X1}, {X1, X2}, {X2, X3}});
        trim::List l = learned({{D, 1}, {F, 1}, {X1, 1}, {X2, 1}, {X3, 1}});
        const Ran r = fit(g, l, priced({{D, {3}}}), 0);
        check(!r.stuck && r.rounds == 2 && level(l, X1) && level(l, X2) && level(l, X3), "held: free nodes elsewhere stay");
    }
    {
        // two dear nodes hold free ones, and one of them is enough: the one that takes less with it, though it is nearer
        const repair::Graph g = links({one(R), one(A), one(D), one(X1), one(X2), one(X3), one(B), one(F)},
                                       {{R, A}, {A, D}, {D, X1}, {D, X2}, {D, X3}, {R, B}, {B, F}});
        trim::List l = learned({{A, 1}, {D, 1}, {X1, 1}, {X2, 1}, {X3, 1}, {B, 1}, {F, 1}});
        const Ran r = fit(g, l, priced({{D, {1}}, {B, {1}}}), 1);
        check(!r.stuck && r.rounds == 2 && !level(l, B) && !level(l, F) && level(l, X3) && level(l, D),
              "held: of two, the one with the least on it");
    }
    {
        // A's third level was paid from a pool: only its second and first are points
        const repair::Graph g = links({one(R), one(A, 3), one(B)}, {{R, A}, {A, B}});
        trim::List l = learned({{A, 3}, {B, 1}});
        const Ran r = fit(g, l, priced({{A, {2, 2, 0}}}), 2);
        check(!r.stuck && r.rounds == 2 && level(l, A) == 1 && level(l, B) == 1, "held: a free top level goes before what hangs on the node");
        l = learned({{A, 2}});
        const Ran s = fit(g, l, priced({{A, {2, 0}}}), 0);
        check(!s.stuck && s.rounds == 2 && !level(l, A), "held: a node whose top level was free, alone");
    }
}

void test_kiln_nodes() {
    // R -> A -> B, R -> D; a mod's node hangs on B
    const repair::Graph g = links({one(R), one(A), one(B), one(D)}, {{R, A}, {A, B}, {R, D}});
    const Spent spent = priced({{A, {1}}, {B, {1}}, {D, {1}}});
    trim::List l = learned({{A, 1}, {B, 1}, {D, 1}});
    Ran r = fit(g, l, spent, 2, {{B, 0x1b}});
    check(!r.stuck && r.rounds == 1 && !level(l, D) && level(l, B) && r.kiln_lost.empty(), "Kiln node: what it hangs on goes last");
    r = fit(g, l, spent, 1, {{B, 0x1b}});
    check(!r.stuck && r.rounds == 1 && level(l, A) && !level(l, B) && r.kiln_lost == std::vector<uint32_t>{0x1b},
          "Kiln node: nothing else is left to give: it goes with the node that holds it, and the rest stays");
}

void test_work() {
    // 255 nodes in fifteen branches of seventeen, a point each: no round may walk the tree once per node
    std::vector<RepairNode> nodes{one(R)};
    std::vector<std::pair<uint32_t, uint32_t>> pairs;
    std::vector<std::pair<uint32_t, int>> all;
    std::map<uint32_t, std::vector<int>> cost, ends;
    for (uint32_t b = 0; b < 15; ++b)
        for (uint32_t k = 0; k < 17; ++k) {
            const uint32_t id = 0x1000 + b * 0x100 + k;
            nodes.push_back(one(id));
            pairs.emplace_back(k ? id - 1 : R, id);
            all.emplace_back(id, 1);
            cost[id] = {1};
            if (!k) ends[id] = {1};
        }
    const repair::Graph g = links(nodes, pairs);
    trim::List l = learned(all);
    Ran r = fit(g, l, priced(cost), 0);
    check(!r.stuck && r.rounds == 255 && r.most <= 2, "work: a whole tree far over its points: " + std::to_string(r.rounds) + " rounds, " +
                                                          std::to_string(r.most) + " walk(s) in the longest");
    l = learned(all);
    r = fit(g, l, priced(ends), 0);  // only the first node of each branch costs: the rest hangs on it
    check(!r.stuck && r.rounds == 255 && r.most <= 32, "work: free branches on dear nodes: " + std::to_string(r.rounds) + " rounds, " +
                                                           std::to_string(r.most) + " walk(s) in the longest");
}
}  // namespace

int main() {
    test_order();
    test_step();
    test_rounds();
    test_held();
    test_kiln_nodes();
    test_work();
    test_sessions();
    std::printf("%s\n", failures ? "trim afford: FAILED" : "trim afford: all tests passed");
    return failures ? 1 : 0;
}
