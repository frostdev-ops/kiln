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

// What could go next, best first: the farthest from a root (one that hangs on a mod's node past the game's caps counts as
// farthest), then the last learned (the highest slot). A node with two levels or more loses its top one; a node at its last
// level leaves the list, and only when nothing learned hangs on it (`strands(list after)`). Ids the tree doesn't know are the
// guard's other steps' business.
template <class Strands>
std::vector<Step> candidates(const repair::Graph& g, const List& l, Strands&& strands) {
    const auto depth = depths(g, l);
    std::vector<std::pair<uint32_t, Step>> rows;
    for (int i = 0; i < kSlots; ++i) {
        const uint32_t id = l.ids[i];
        if (!id) continue;
        const auto it = g.at.find(id);
        if (it == g.at.end() || g.nodes[it->second].type == kRoot) continue;
        const RepairNode& n = g.nodes[it->second];
        const int level = l.levels[i] >> 5;
        if (n.max_level > 0 && level == 0) continue;  // not learned
        Step s{i, 0, true};
        if (n.max_level > 0 && level > 1) {
            s.remove = false;
            s.byte = static_cast<uint8_t>(((level - 1) << 5) | (l.levels[i] & 0x1f));
        } else {
            List after = l;
            apply(after, s);
            if (strands(after)) continue;
        }
        const auto d = depth.find(id);
        rows.emplace_back(d == depth.end() ? UINT32_MAX : d->second, s);
    }
    std::sort(rows.begin(), rows.end(), [](const auto& a, const auto& b) {
        return a.first != b.first ? a.first > b.first : a.second.slot > b.second.slot;
    });
    std::vector<Step> out;
    out.reserve(rows.size());
    for (const auto& r : rows) out.push_back(r.second);
    return out;
}

// The one step to take: the first candidate that lowers the game's sum of spent points (`spent_with(list)`; no value: it can't
// be told, and there is no step, so the game's own answer stands). When none lowers it (a free or pool-paid node hangs on a
// dear one), the first removal, to get at what it hangs on.
template <class SpentWith>
std::optional<Step> choose(const std::vector<Step>& c, const List& l, SpentWith&& spent_with) {
    if (c.empty()) return std::nullopt;
    const std::optional<int> now = spent_with(l);
    if (!now) return std::nullopt;
    for (const Step& s : c) {
        List after = l;
        apply(after, s);
        const std::optional<int> then = spent_with(after);
        if (!then) return std::nullopt;
        if (*then < *now) return s;
    }
    for (const Step& s : c)
        if (s.remove) return s;
    return std::nullopt;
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

    void take(const Step& s) {
        ++rounds;
        ++gone[s.slot];
        apply(after, s);
    }
    int levels_given() const {
        int n = 0;
        for (uint8_t g : gone) n += g;
        return n;
    }
    // (node, level byte: the levels given back in the top three bits), in list order: what a strip record holds
    std::vector<std::pair<uint32_t, uint8_t>> given() const {
        std::vector<std::pair<uint32_t, uint8_t>> out;
        for (int i = 0; i < kSlots; ++i)
            if (gone[i]) out.emplace_back(before.ids[i], static_cast<uint8_t>(std::min<int>(gone[i], 7) << 5));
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
