// SPDX-License-Identifier: MIT
// kiln.skills: a server's players can all join between two reads of the login guard's records; none may be lost (strip_ring.h).
#include <cstdio>
#include <string>

#include "strip_ring.h"

using kiln::skills::StripRing;

namespace {
int failures = 0;
void check(bool ok, const std::string& what) {
    std::printf("  %s %s\n", ok ? "ok  " : "FAIL", what.c_str());
    if (!ok) ++failures;
}
}  // namespace

int main() {
    StripRing r;
    check(r.newest() == 0 && r.after(0).empty() && !r.find(1), "empty");
    // sixteen players, 256 nodes each
    for (uint32_t player = 0; player < 16; ++player)
        for (uint32_t part = 0; part < 16; ++part) {
            KilnSkillsStrip& s = r.add(7);
            s.entity = player, s.count = 16, s.ids[0] = part;
        }
    const auto all = r.after(0);
    bool whole = all.size() == 256;
    for (size_t i = 0; whole && i < all.size(); ++i)
        whole = all[i].seq == i + 1 && all[i].step == 7 && all[i].entity == i / 16 && all[i].ids[0] == i % 16;
    check(whole, "sixteen whole trees between two reads: every record is there, oldest first");
    check(r.after(250).size() == 6 && r.after(256).empty(), "only what is newer than the last read");
    r.add(8).entity = 99;
    check(r.newest() == 257 && !r.find(1) && r.find(2) && r.find(257)->entity == 99 && r.after(0).size() == 256 && r.after(0).front().seq == 2,
          "past its size the oldest goes");
    std::printf("%s\n", failures ? "strip ring: FAILED" : "strip ring: all tests passed");
    return failures ? 1 : 0;
}
