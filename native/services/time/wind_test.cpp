// SPDX-License-Identifier: MIT
// kiln.wind's portable part (wind_core.h) on the host: the game's fade, the cloud drift's blend and heading, the handle
// lookup in a fake WeatherSystem (empty layer list, stale handle, no resource), and Kiln's wind rule.
#include <cstdio>
#include <limits>

#include "wind_fake_test.h"

namespace {
using namespace kiln::wind;
using namespace kiln::wind::test;
int failures = 0;
void check(bool ok, const char* what) { std::printf("%s %s\n", ok ? "PASS" : "FAIL", what); failures += !ok; }
bool near(double a, double b, double e = 1e-3) { return std::fabs(a - b) <= e; }
bool same_heading(double a, double b, double e = 1e-2) { return std::fabs(std::remainder(a - b, 360.0)) <= e; }

void fade_tests() {
    check(near(fade(0, 10 * kSecond, 20 * kSecond), 0.5) && near(fade(0, 30 * kSecond, 20 * kSecond), 1) &&
              near(fade(5 * kSecond, 0, 20 * kSecond), 0) && near(fade(0, 1, 0), 1),
          "the fade is how far into its time an instance is, 1 without a fade");
    check(near(fade(0, kForever, 20 * kSecond), 1) && near(fade(kForever, 5, 20 * kSecond), 0) &&
              near(fade(INT64_MIN, 5, 20 * kSecond), 1),
          "an instance that never ends does not fade out, and the clock's ends saturate as the game's do");
}

void heading_tests() {
    check(same_heading(heading_of(0), 90) && same_heading(heading_of(kPi / 2), 0) && same_heading(heading_of(kPi), 270) &&
              same_heading(heading_of(-kPi / 2), 180),
          "rotation 0 goes east, a quarter turn north, a half turn west (compass: 0 north, 90 east)");
    float x = 0, z = 0;
    direction_of(90, &x, &z);
    check(near(x, 1) && near(z, 0), "heading 90 is +x");
    direction_of(0, &x, &z);
    check(near(x, 0) && near(z, 1), "heading 0 is +z");
}

void blend_tests() {
    check(!blend(nullptr, nullptr, 0).has, "no instance, no drift");
    const Cloud north_of_all{kPi / 2, 20.0f, 0, kForever, 20 * kSecond, 20 * kSecond};
    check(blend(nullptr, &north_of_all, kSecond).heading == 0.0f, "due north is 0, never 360");
    const Cloud only{0.0f, 20.0f, 0, kForever, 20 * kSecond, 20 * kSecond};
    const Drift d = blend(nullptr, &only, 5 * kSecond);
    check(d.has && near(d.heading, 90) && near(d.speed, 20), "one instance is the drift, whatever its fade");
    // the old one fades out from 100 s over 20 s, the new one in: halfway both weigh a half
    Cloud old{0.0f, 10.0f, 0, 120 * kSecond, 20 * kSecond, 20 * kSecond};          // east, 10 m/s
    Cloud now{kPi / 2, 30.0f, 100 * kSecond, kForever, 20 * kSecond, 20 * kSecond};  // north, 30 m/s
    const Drift start = blend(&old, &now, 100 * kSecond), half = blend(&old, &now, 110 * kSecond),
                after = blend(&old, &now, 121 * kSecond);
    check(near(start.heading, 90) && near(start.speed, 10), "at the roll the drift is still the old one");
    check(near(half.heading, 45, 0.1) && near(half.speed, 20, 0.1), "halfway through the game's fade it is halfway");
    check(near(after.heading, 0, 0.1) && near(after.speed, 30), "after the fade it is the new one");
    // 350 and 10 degrees: the shorter way goes through north, not through south
    Cloud a = old, b = now;
    a.rotation = kPi / 2 + 10 * kPi / 180;  // heading 350
    b.rotation = kPi / 2 - 10 * kPi / 180;  // heading 10
    const Drift north = blend(&a, &b, 110 * kSecond);
    check(near(north.heading, 0, 0.1) || near(north.heading, 360, 0.1), "a turn over north takes the shorter way");
    // an old instance past its despawn counts for nothing even without a fade time
    Cloud gone = old;
    gone.fade_out = 0;
    check(near(blend(&gone, &now, 125 * kSecond).heading, 0, 0.1), "an instance past its despawn counts for nothing");
}

void table_tests() {
    Fake f;
    const uint32_t h = f.add(5, 7, 0, 1, 0.0f, 18.0f, 0, kForever);
    check(find_instance(f.ws.data(), h, f.l) == f.entries[1].data() + 72 + 8, "a handle finds its instance on page 1");
    check(!find_instance(f.ws.data(), 0, f.l) && !find_instance(f.ws.data(), h + 0x10000, f.l) &&
              !find_instance(f.ws.data(), 9 | 7u << 16, f.l),
          "no handle, a stale generation and a slot outside the table find nothing");
    Fake wide(80);  // the client exe's entries are 80 bytes
    const uint32_t hw = wide.add(2, 3, 0, 0, 0.0f, 25.0f, 0, kForever);
    wide.running(hw, 0);
    check(find_instance(wide.ws.data(), hw, wide.l) == wide.entries[0].data() + 160 + 8 && near(wide.drift(kSecond).speed, 25),
          "the client copy's 80-byte entries are read with its stride");

    check(!f.drift(kSecond).has, "a layer with nothing running has no drift");
    f.running(h + 0x10000, 0);
    check(!f.drift(kSecond).has, "a stale handle is no drift");
    f.running(h, 0);
    const Drift d = f.drift(kSecond);
    check(d.has && near(d.heading, 90) && near(d.speed, 18), "the running cloud instance is the drift");
    check(f.drift(kSecond, false).has, "without the resource (no fade times) there is still a drift");
    Fake::put<uint64_t>(f.ws, f.l.layer_count, 0);
    check(!f.drift(kSecond).has, "an empty layer list has no drift");
    Fake::put<uint64_t>(f.ws, f.l.layer_count, 1);
    const uint32_t front = f.add(1, 2, 3, 0, 0.0f, 3.0f, 0, kForever);  // a rain front, layer 3
    f.running(front, 0);
    check(!f.drift(kSecond).has, "only the cloud layer's instances are the drift");
    const uint32_t odd = f.add(2, 2, 0, 0, std::numeric_limits<float>::quiet_NaN(), 3.0f, 0, kForever);
    f.running(odd, 0);
    check(!f.drift(kSecond).has, "a rotation that is not a number is no drift");

    // old -> new through the resource's fade times (phenomenon 0 fades 20 s, phenomenon 1 30 s)
    Fake g;
    const uint32_t before = g.add(0, 1, 0, 0, 0.0f, 10.0f, 0, 120 * kSecond);
    const uint32_t current = g.add(1, 1, 0, 1, 0.0f, 30.0f, 100 * kSecond, kForever);
    g.running(current, before);
    // at 110 s: the old one weighs 10/20, the new one 10/30: share of the new = 0.4
    check(near(g.drift(110 * kSecond).speed, 10 + 0.4 * 20, 0.01), "the fade times come from the phenomenon table");
    check(layout_ok(g.l) && !layout_ok(Layout{}), "the layout is checked before it is used");
    Layout bad = g.l;
    bad.phenomenon_stride = 0x60;
    check(!layout_ok(bad), "a fade time outside the phenomenon record turns kiln.wind off");
    bad = g.l;
    bad.despawn_fade = -1;
    check(!layout_ok(bad), "a constant sigdb does not give turns kiln.wind off");
}

Drift at_speed(float speed) {
    Drift d;
    d.has = true;
    d.speed = speed;
    d.heading = 90;
    return d;
}

void rule_tests() {
    const Drift none;
    check(near(strength(none, 0, 0, 0), 0.10) && force_of(strength(none, 0, 0, 0)) == KILN_WIND_CALM,
          "no drift and dry: 0.10, calm");
    check(near(strength(at_speed(10), 0, 0, 0), 0.10) && near(strength(at_speed(5), 0, 0, 0), 0.10) &&
              near(strength(at_speed(35), 0, 0, 0), 0.50) && near(strength(at_speed(80), 0, 0, 0), 0.50),
          "dry: 0.10 at 10 m/s and below, 0.50 at 35 m/s and above");
    check(force_of(strength(at_speed(35), 0, 0, 0)) == KILN_WIND_BREEZY, "dry weather is never strong");
    bool strong = true;
    for (float s : {20.0f, 25.0f, 28.0f, 30.0f}) strong &= force_of(strength(at_speed(s), 1, 0, 0)) == KILN_WIND_STRONG;
    check(strong && force_of(strength(at_speed(25), 0, 1, 0)) == KILN_WIND_STRONG,
          "rain or snow under a fast drift is strong");
    check(force_of(strength(at_speed(35), 1, 0, 0)) == KILN_WIND_STORM, "rain under the fastest drift is a storm");
    check(force_of(strength(at_speed(10), 1, 0, 0)) == KILN_WIND_BREEZY, "rain under a slow drift is breezy");
    check(near(strength(at_speed(19.375f), 1, 0, 0), 0.55) && force_of(strength(at_speed(19.375f), 1, 0, 0)) == KILN_WIND_STRONG,
          "exactly 0.55 is strong");
    check(near(strength(none, 0, 0, 1), 0.75) && near(strength(at_speed(35), 0, 0, 1), 1.0) &&
              near(strength(at_speed(35), 0.5f, 0.5f, 0), 0.80),
          "a blizzard weighs 0.65, rain and snow together 0.30");
    check(force_of(strength(none, 0, 0, 1)) == KILN_WIND_STORM && force_of(strength(at_speed(10), 0, 0, 1)) == KILN_WIND_STORM,
          "a full blizzard is a storm, whatever the drift");
    const float nan = std::numeric_limits<float>::quiet_NaN();
    check(strength(at_speed(nan), nan, nan, nan) >= 0.0f && strength(at_speed(nan), nan, nan, nan) <= 1.0f,
          "numbers that are none give a strength in range");

    const float dry[4] = {1, 0, 0, 0};
    KilnWindAt w{};
    fill_wind(none, dry, &w);
    check(!w.has_direction && w.dir_x == 0 && w.dir_z == 0 && w.heading_deg == 0, "no drift: no direction");
    fill_wind(at_speed(20), dry, &w);
    check(w.has_direction && near(w.dir_x, 1) && near(w.dir_z, 0) && near(w.heading_deg, 90), "the direction is the drift's");
}

void input_tests() {
    int64_t v = 0;
    check(to_fixed(1.5, &v) && v == 3ll << 31 && to_fixed(-2, &v) && v == -(2ll << 32), "metres become 32.32 fixed");
    check(!to_fixed(std::numeric_limits<double>::quiet_NaN(), &v) && !to_fixed(std::numeric_limits<double>::infinity(), &v) &&
              !to_fixed(2e6, &v),
          "a position that is none is refused");
    const float good[4] = {0.25f, 0.75f, 0, 0}, bad[4] = {0, 2, 0, 0}, nan[4] = {std::numeric_limits<float>::quiet_NaN()};
    check(sample_ok(good) && !sample_ok(bad) && !sample_ok(nan), "a sample that is not weights is not passed on");
}
}  // namespace

int main() {
    fade_tests();
    heading_tests();
    blend_tests();
    table_tests();
    rule_tests();
    input_tests();
    std::printf("%s: %d failed\n", failures ? "FAILED" : "OK", failures);
    return failures ? 1 : 0;
}
