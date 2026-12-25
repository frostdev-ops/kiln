// SPDX-License-Identifier: MIT
// kiln.skills: a tree that costs more than its character has skill points gives back one level at a time instead of being
// reset whole (trim_afford.h). A made-up tree of five game nodes:
//
//   R (root) -> A (3 levels) -> B -> C
//   R -> D
#include <cstdio>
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

std::string show(const std::vector<trim::Step>& steps) {
    std::string s;
    for (const trim::Step& x : steps) s += std::to_string(x.slot) + (x.remove ? "x " : "-" + std::to_string(x.byte >> 5) + " ");
    return s;
}

// rounds as the login guard runs them, against a game that accepts `budget` points; the number of rounds, -1: no step left
int run(const repair::Graph& g, trim::List& l, const Prices& price, int budget) {
    for (int round = 0; round < 100; ++round) {
        if (price(l) <= budget) return round;
        const auto step = trim::choose(trim::candidates(g, l, strands_of(g)), l,
                                       [&](const trim::List& x) { return std::optional<int>(price(x)); });
        if (!step) return -1;
        trim::apply(l, *step);
        if (strands_of(g)(l)) return -2;
    }
    return -3;
}

void test_candidates() {
    const repair::Graph g = tree();
    // C is the farthest; B holds C, so it stays; D and A are one step from the root, D learned later
    check(show(trim::candidates(g, full(), strands_of(g))) == "2x 3x 0-2 ",
          "candidates: farthest first, then last learned, never one a learned node hangs on");
    trim::List l = full();
    l.ids[2] = 0, l.levels[2] = 0;
    check(show(trim::candidates(g, l, strands_of(g))) == "1x 3x 0-2 ", "candidates: B may go once C is gone");
    l = full();
    l.levels[0] = (1 << 5) | 5, l.ids[1] = 0, l.ids[2] = 0;
    check(show(trim::candidates(g, l, strands_of(g))) == "3x 0x ", "candidates: a node at its last level leaves the list");
    const auto steps = trim::candidates(g, full(), strands_of(g));
    check(steps.size() == 3 && steps[2].byte == ((2 << 5) | 5), "candidates: a level cut keeps the byte's low bits");
}

void test_choose() {
    const repair::Graph g = tree();
    const auto spent = [](const Prices& p) { return [p](const trim::List& x) { return std::optional<int>(p(x)); }; };
    Prices p;
    p.c = 0;  // the farthest node costs nothing: giving it back would help nobody
    auto s = trim::choose(trim::candidates(g, full(), strands_of(g)), full(), spent(p));
    check(s && s->slot == 3 && s->remove, "choose: the first candidate that lowers the game's sum");
    p.d = 0, p.a = 0;  // only B costs, and C (free) hangs on it
    s = trim::choose(trim::candidates(g, full(), strands_of(g)), full(), spent(p));
    check(s && s->slot == 2 && s->remove, "choose: nothing lowers it: the farthest removal, to get at what it hangs on");
    s = trim::choose(trim::candidates(g, full(), strands_of(g)), full(), [](const trim::List&) { return std::optional<int>(); });
    check(!s, "choose: the game can't say what is spent: no step");
    trim::List none;
    check(!trim::choose(trim::candidates(g, none, strands_of(g)), none, spent(Prices{})), "choose: an empty list: no step");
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
    check(run(g, l, p, 3) == 4 && l.ids[0] == A && (l.levels[0] >> 5) == 1, "rounds: then a level of A at a time");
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
    check(trim::copy_text(full()) == "0x00000020 3\n0x00000030 1\n0x00000040 1\n0x00000050 1\n", "copy: a line per learned node, id and level");
}
}  // namespace

int main() {
    test_candidates();
    test_choose();
    test_rounds();
    test_sessions();
    std::printf("%s\n", failures ? "trim afford: FAILED" : "trim afford: all tests passed");
    return failures ? 1 : 0;
}
