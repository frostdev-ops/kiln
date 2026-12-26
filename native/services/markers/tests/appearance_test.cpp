// SPDX-License-Identifier: MIT
#include <cmath>
#include <cstdio>
#include "store.h"

static int checks = 0, failures = 0;
#define CHECK(c) do { ++checks; if (!(c)) { ++failures; std::printf("FAIL %d: %s\n", __LINE__, #c); } } while (0)
int main() {
    KilnMarkerSpecEx s{};
    s.base.size = sizeof s;
    s.base.surfaces = KILN_MARKER_WORLD;
    s.base.key = {"health", 6};
    s.base.position = {1, 2, 3};
    s.base.show_icon = 1;
    kmk::Record rec;
    std::string_view key;
    CHECK(!kmk::validate_spec(s.base, &rec, &key));
    s.appearance = 0x80000000;
    CHECK(kmk::validate_spec(s.base, &rec, &key));
    s.appearance = KILN_MARKER_APPEAR_BAR;
    s.bar = std::nanf("");
    CHECK(kmk::validate_spec(s.base, &rec, &key));
    s.bar = 1.1f;
    CHECK(kmk::validate_spec(s.base, &rec, &key));
    s.bar = .75f;
    s.shape = 4;
    CHECK(kmk::validate_spec(s.base, &rec, &key));
    s.shape = 2;
    s.scale = 1.0f;  // non-zero without KILN_MARKER_APPEAR_SCALE must be refused
    CHECK(kmk::validate_spec(s.base, &rec, &key));
    s.scale = 0.0f;
    CHECK(!kmk::validate_spec(s.base, &rec, &key));
    s.appearance = KILN_MARKER_APPEAR_SCALE;
    s.scale = 0.0f;
    CHECK(!kmk::validate_spec(s.base, &rec, &key) && rec.scale == 1.0f);
    s.scale = -1.0f;
    CHECK(!kmk::validate_spec(s.base, &rec, &key) && rec.scale == 1.0f);
    s.scale = std::nanf("");
    CHECK(!kmk::validate_spec(s.base, &rec, &key) && rec.scale == 1.0f);
    s.scale = 1e38f;
    CHECK(!kmk::validate_spec(s.base, &rec, &key) && rec.scale == 8.0f);
    s.scale = 1e-30f;
    CHECK(!kmk::validate_spec(s.base, &rec, &key) && rec.scale == 0.1f);
    s.scale = 1.5f;
    CHECK(!kmk::validate_spec(s.base, &rec, &key) && rec.appearance == KILN_MARKER_APPEAR_SCALE && rec.scale == 1.5f);
    s.appearance = KILN_MARKER_APPEAR_BAR | KILN_MARKER_APPEAR_DISTANCE | KILN_MARKER_APPEAR_SHAPE | KILN_MARKER_APPEAR_SCALE;
    s.image = 42;
    CHECK(!kmk::validate_spec(s.base, &rec, &key) && rec.appearance == (7u | KILN_MARKER_APPEAR_SCALE) &&
          rec.bar == .75f && rec.shape == 2 && rec.image == 42 && rec.scale == 1.5f);
    auto other = rec; other.bar = .5f; CHECK(!rec.same(other));
    other = rec; other.image = 43; CHECK(!rec.same(other));
    other = rec; other.scale = 2.0f; CHECK(!rec.same(other));
    // A v1 reader must not touch memory beyond the original prefix.
    s.base.size = sizeof(KilnMarkerSpec);
    s.scale = 1.5f;
    CHECK(!kmk::validate_spec(s.base, &rec, &key));
    CHECK(rec.appearance == 0 && rec.image == 0 && rec.shape == 0 && rec.scale == 0.0f);
    std::printf("appearance_test: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
