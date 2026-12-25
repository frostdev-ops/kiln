// SPDX-License-Identifier: MIT
// kiln.skills: a tree that costs more than the character has skill points (a mod that made skills cheaper is gone, a node's
// cost was raised). The game's join check resets such a tree whole, for free. The login guard gives back one level at a time
// instead, and the game's own check judges the tree again each step until it passes, so the rest of the tree stays. Pure: the
// list, the game's sum of spent points and "would something be left hanging" come in as values and functions
// (tests/test_trim_afford.cpp).
#pragma once
#include <algorithm>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <deque>
#include <optional>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "save_repair.h"

namespace kiln::skills::trim {

inline constexpr int kSlots = 256;  // UnlockedSkillNodes: 256 ids and their level bytes
// A list can't give back more than 256 slots of 7 levels; a session past this is a list that something keeps refilling.
inline constexpr int kMaxRounds = kSlots * 8;

struct List {
    uint32_t ids[kSlots] = {};
    uint8_t levels[kSlots] = {};  // top three bits: the level; the low five are the game's
    bool operator==(const List& o) const {
        return std::memcmp(ids, o.ids, sizeof ids) == 0 && std::memcmp(levels, o.levels, sizeof levels) == 0;
    }
};

struct Step {
    int slot = -1;
    uint8_t byte = 0;     // the slot's new level byte (not read for a removal)
    bool remove = false;  // the node leaves the list
};

inline void apply(List& l, const Step& s) {
    if (s.remove)
        l.ids[s.slot] = 0, l.levels[s.slot] = 0;
    else
        l.levels[s.slot] = s.byte;
}

// How far from a root each learned node is, over learned nodes only.
inline std::unordered_map<uint32_t, uint32_t> depths(const repair::Graph& g, const List& l) {
    const std::unordered_set<uint32_t> learned(l.ids, l.ids + kSlots);
    std::unordered_map<uint32_t, uint32_t> depth;
    std::deque<uint32_t> next;
    for (uint32_t root : g.roots) depth.emplace(root, 0), next.push_back(root);
    while (!next.empty()) {
        const uint32_t id = next.front();
        next.pop_front();
        const auto it = g.at.find(id);
        if (it == g.at.end()) continue;
        const uint32_t further = depth.at(id) + 1;
        for (uint32_t nb : g.nodes[it->second].links)
            if (learned.count(nb) && depth.emplace(nb, further).second) next.push_back(nb);
    }
    return depth;
}

// The learned nodes' slots in the order they go: the farthest from a root first (one that hangs on a mod's node past the game's
// caps counts as farthest), then the last learned (the highest slot). Ids the tree doesn't know are the guard's other steps'
// business.
inline std::vector<int> order(const repair::Graph& g, const List& l) {
    const auto depth = depths(g, l);
    std::vector<std::pair<uint32_t, int>> rows;
    for (int i = 0; i < kSlots; ++i) {
        const uint32_t id = l.ids[i];
        if (!id) continue;
        const auto it = g.at.find(id);
        if (it == g.at.end() || g.nodes[it->second].type == kRoot) continue;
        if (g.nodes[it->second].max_level > 0 && !(l.levels[i] >> 5)) continue;  // not learned
        const auto d = depth.find(id);
        rows.emplace_back(d == depth.end() ? UINT32_MAX : d->second, i);
    }
    std::sort(rows.begin(), rows.end(), [](const auto& a, const auto& b) { return a.first != b.first ? a.first > b.first : a.second > b.second; });
    std::vector<int> out;
    out.reserve(rows.size());
    for (const auto& r : rows) out.push_back(r.second);
    return out;
}

// One level less of a slot's node: a node with two levels or more loses its top one, any other leaves the list.
inline Step less(const repair::Graph& g, const List& l, int slot) {
    const auto it = g.at.find(l.ids[slot]);
    const int level = l.levels[slot] >> 5;
    if (it == g.at.end() || g.nodes[it->second].max_level == 0 || level < 2) return {slot, 0, true};
    return {slot, static_cast<uint8_t>(((level - 1) << 5) | (l.levels[slot] & 0x1f)), false};
}

// What a list would leave hanging on nothing: the slots of the game's nodes, and how many Kiln nodes (the shadow table's).
struct Loose {
    std::vector<int> slots;
    int kiln = 0;
    bool none() const { return slots.empty() && kiln == 0; }
};

// The one step to take. `spent_with(list)`: the game's sum of spent points (no value: it can't be told, there is no step, and the
// game's own answer stands). `loose_with(list)`: what that list would leave hanging. A walk over the tree each, so it is asked only
// about a step that would be taken, or about the nodes that are dear when no single step helps.
template <class LooseWith, class SpentWith>
std::optional<Step> next_step(const repair::Graph& g, const List& l, LooseWith&& loose_with, SpentWith&& spent_with) {
    const std::vector<int> slots = order(g, l);
    if (slots.empty()) return std::nullopt;
    const std::optional<int> now = spent_with(l);
    if (!now) return std::nullopt;
    bool told = true;
    const auto lowers = [&](const List& after) {
        const std::optional<int> then = spent_with(after);
        told = told && then.has_value();
        return then && *then < *now;
    };
    const auto with = [&l](const Step& s) {
        List after = l;
        apply(after, s);
        return after;
    };
    // the first that lowers the sum and holds nothing
    for (const int slot : slots) {
        const Step s = less(g, l, slot);
        const List after = with(s);
        const bool lower = lowers(after);
        if (!told) return std::nullopt;
        if (lower && (!s.remove || loose_with(after).none())) return s;
    }
    // None does. A dear node holds others (free ones, or a Kiln node), or its top levels were free (paid from a pool). Of the nodes
    // that lower the sum once they are gone: the one with the least on it, one that holds a Kiln node last of all.
    struct Dear {
        Step own;
        Loose holds;
    };
    std::optional<Dear> best;
    const auto weight = [](const Loose& h) { return std::pair{h.kiln > 0, h.slots.size() + static_cast<size_t>(h.kiln)}; };
    for (const int slot : slots) {
        const Step own = less(g, l, slot);
        Dear d{own, {}};
        bool lower = false;
        if (!own.remove) lower = lowers(with({slot, static_cast<uint8_t>((1 << 5) | (l.levels[slot] & 0x1f)), false}));
        if (!lower) {
            const List gone = with({slot, 0, true});
            if ((lower = lowers(gone))) d.holds = loose_with(gone);
        }
        if (!told) return std::nullopt;
        if (lower && (!best || weight(d.holds) < weight(best->holds))) best = std::move(d);
    }
    if (!best) return std::nullopt;
    // its own free levels first, then what hangs on it, the farthest first; a Kiln node goes with the last game node that holds it
    if (!best->own.remove || best->holds.slots.empty()) return best->own;
    std::optional<Step> holder;
    for (const int slot : slots) {
        if (std::find(best->holds.slots.begin(), best->holds.slots.end(), slot) == best->holds.slots.end()) continue;
        const Step s = less(g, l, slot);
        const Loose left = s.remove ? loose_with(with(s)) : Loose{};
        if (left.none()) return s;
        if (left.slots.empty() && !holder) holder = s;
    }
    return holder;
}

// The copy: a line per learned node, "0x0000abcd 2" (id, level), in list order.
inline std::string copy_text(const List& l) {
    std::string out;
    for (int i = 0; i < kSlots; ++i) {
        if (!l.ids[i]) continue;
        char line[32];
        std::snprintf(line, sizeof line, "0x%08x %u\n", l.ids[i], static_cast<unsigned>(l.levels[i] >> 5));
        out += line;
    }
    return out;
}

// What one character's tree has given back, from the first round until the game's check passes.
struct Session {
    List before;  // as it was
    List after;   // what the last round left
    int rounds = 0;
    uint8_t gone[kSlots] = {};  // levels given back, per slot (a removed node without levels counts as one)
    std::string copy;  // where the login guard wrote `before`
    std::vector<std::pair<uint32_t, uint8_t>> kiln;  // Kiln nodes (id, level) that went with the game node that held them

    void take(const Step& s) {
        ++rounds;
        ++gone[s.slot];
        apply(after, s);
    }
    int levels_given() const {
        int n = 0;
        for (uint8_t g : gone) n += g;
        for (const auto& [_, level] : kiln) n += level;
        return n;
    }
    // (node, level byte: the levels given back in the top three bits), in list order, then the Kiln nodes: what a strip record holds
    std::vector<std::pair<uint32_t, uint8_t>> given() const {
        std::vector<std::pair<uint32_t, uint8_t>> out;
        for (int i = 0; i < kSlots; ++i)
            if (gone[i]) out.emplace_back(before.ids[i], static_cast<uint8_t>(std::min<int>(gone[i], 7) << 5));
        for (const auto& [id, level] : kiln) out.emplace_back(id, static_cast<uint8_t>(std::min<int>(level, 7) << 5));
        return out;
    }
};

// The sessions under way, by where the list is in memory. A list that isn't what the last round left is another player's, or
// another save's: it starts over.
class Sessions {
  public:
    Session& open(uintptr_t at, const List& now, bool* fresh) {
        auto it = m_.find(at);
        *fresh = it == m_.end() || !(it->second.after == now);
        if (!*fresh) return it->second;
        if (m_.size() >= 64) m_.clear();
        Session& s = m_[at];
        s = Session{};
        s.before = s.after = now;
        return s;
    }
    // The check passed the list: its session, once; nothing when the list isn't the one the rounds left.
    std::optional<Session> close(uintptr_t at, const List& now) {
        const auto it = m_.find(at);
        if (it == m_.end()) return std::nullopt;
        std::optional<Session> out;
        if (it->second.after == now) out = it->second;
        m_.erase(it);
        return out;
    }
    void drop(uintptr_t at) { m_.erase(at); }
    void clear() { m_.clear(); }
    bool empty() const { return m_.empty(); }

  private:
    std::unordered_map<uintptr_t, Session> m_;
};

}  // namespace kiln::skills::trim
