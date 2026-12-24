// SPDX-License-Identifier: MIT
// native/services/play_clock.h on the host: ten seconds are ten seconds at 25 and at 60 steps a second, a slower server
// keeps the 250 steps it always had, one that stood still uses up one step, and asking twice in a step counts nothing
// twice. Every native limit meant in seconds reads this clock.
#include <cstdio>

#include "../../play_clock.h"

namespace {
int failures = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    failures += !ok;
}
uint64_t t = 5000;
uint64_t fake() { return t; }
// `seconds` of steps at `rate` a second, ticked `ticks` times each; the time the clock counted
uint64_t run(kiln::PlayClock& c, uint64_t rate, uint64_t seconds, int ticks = 1) {
    const uint64_t from = t, before = c.ms();
    for (uint64_t i = 1; i <= rate * seconds; ++i) {
        t = from + i * 1000 / rate;
        for (int k = 0; k < ticks; ++k) c.tick();
    }
    return c.ms() - before;
}
}  // namespace

int main() {
    kiln::PlayClock c;
    c.now = fake;
    c.tick();
    check(c.ms() == 0, "the first look counts nothing");
    check(run(c, 25, 10) == 10000, "10 s at 25 steps a second are 10 s");
    check(run(c, 60, 10) == 10000, "10 s at 60 steps a second are 10 s");
    check(run(c, 60, 10, 4) == 10000, "several modules asking in a step count nothing twice");
    check(run(c, 10, 25) == 10000, "a server at 10 steps a second has its 250 steps for 10 s, as before");
    const uint64_t before = c.ms();
    t += 60000;
    c.tick();
    check(c.ms() - before == 40, "a server that stood still for a minute has used up one step");
    return failures ? 1 : 0;
}
