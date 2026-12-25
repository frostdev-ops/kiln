// SPDX-License-Identifier: MIT
// kiln.skills: what the login guard took out of joining characters' trees (KilnSkillsStrip), the newest kMax records. Kiln.Skills
// reads them now and then (GameTree.TakeStrips), so a record must outlive a whole server joining at once. Pure
// (tests/test_strip_ring.cpp); the caller locks.
#pragma once
#include <algorithm>
#include <cstdint>
#include <vector>

#include "kiln_skills.h"

namespace kiln::skills {

class StripRing {
  public:
    // Sixteen players who each lose a whole tree: 256 nodes, sixteen to a record.
    static constexpr size_t kMax = 256;

    // The next record: its number and step are set, the rest is the caller's.
    KilnSkillsStrip& add(uint64_t step) {
        KilnSkillsStrip s{};
        s.seq = ++newest_;
        s.step = step;
        KilnSkillsStrip* at = ring_.size() < kMax ? &ring_.emplace_back() : &ring_[(s.seq - 1) % kMax];
        *at = s;
        return *at;
    }
    KilnSkillsStrip* find(uint64_t seq) {
        for (KilnSkillsStrip& s : ring_)
            if (s.seq == seq) return &s;
        return nullptr;
    }
    // The records after `seq`, oldest first.
    std::vector<KilnSkillsStrip> after(uint64_t seq) const {
        std::vector<KilnSkillsStrip> v;
        for (const KilnSkillsStrip& s : ring_)
            if (s.seq > seq) v.push_back(s);
        std::sort(v.begin(), v.end(), [](const auto& a, const auto& b) { return a.seq < b.seq; });
        return v;
    }
    uint64_t newest() const { return newest_; }

  private:
    std::vector<KilnSkillsStrip> ring_;
    uint64_t newest_ = 0;
};

}  // namespace kiln::skills
