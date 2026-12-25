// SPDX-License-Identifier: MIT
// Host unit tests for body_proportions_core.h: lengths in a pose and thickness in its matrices.
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <limits>

#include "body_proportions_core.h"
#include "bone_test_skeleton.h"

namespace {

int g_fail = 0;
void check(bool ok, const char* msg) {
    if (!ok) {
        std::fprintf(stderr, "FAIL: %s\n", msg);
        ++g_fail;
    }
}
bool near(float a, float b, float eps = 1e-4f) { return std::fabs(a - b) <= eps; }

using skel::Body;

float toe_y(const Body& b, uint32_t toe) { return skel::matrices(b)[toe].m[13]; }

void legs(kbl::Sizes& s, float length) {
    for (uint32_t j : {2u, 3u, 4u, 6u, 7u, 8u}) check(s.set(j, length, 1), "a leg bone takes a length");
}

void all_one_is_the_games_pose() {
    Body b, was;
    b.turn(3, skel::about(0, 0, 1, 40));
    was = b;
    kbl::apply_lengths(b.pose(), kbl::Sizes{}, true);
    check(!std::memcmp(b.turns, was.turns, sizeof b.turns) && !std::memcmp(b.places, was.places, sizeof b.places) &&
              !std::memcmp(b.sizes, was.sizes, sizeof b.sizes),
          "all 1: the pose stays bit for bit");
    kbl::Thickness t;
    check(!kbl::thickness_of(kbl::Sizes{}, kbl::kJoints, nullptr, t), "all 1: no matrix is to be touched");
}

void feet_stay_on_the_ground() {
    for (float length : {0.75f, 1.3f}) {
        Body b;
        const float left = toe_y(b, 5), right = toe_y(b, 9), hips = b.places[1 * 4 + 1];
        kbl::Sizes s;
        legs(s, length);
        kbl::apply_lengths(b.pose(), s, true);
        check(near(toe_y(b, 5), left, 1e-3f) && near(toe_y(b, 9), right, 1e-3f), "standing: both feet keep their height");
        check(length < 1 ? b.places[1 * 4 + 1] < hips - 0.1f : b.places[1 * 4 + 1] > hips + 0.1f,
              "shorter legs let the hips down, longer ones lift them");
        const auto m = skel::matrices(b);
        check(near(skel::distance(m[2].row(3), m[3].row(3)), 0.42f * length, 1e-3f), "the thigh has the new length");
    }
    // one knee drawn up: the foot that stands keeps its height
    Body b;
    b.turn(2, skel::about(0, 0, 1, -30));  // the left thigh away from straight down
    b.turn(3, skel::about(0, 0, 1, -100));
    const float standing = toe_y(b, 9);
    check(toe_y(b, 5) > standing + 0.05f, "the left foot is off the ground");
    kbl::Sizes s;
    legs(s, 0.75f);
    kbl::apply_lengths(b.pose(), s, true);
    check(near(toe_y(b, 9), standing, 1e-3f), "walking: the standing foot keeps its height");
}

void sitting_leaves_the_hips() {
    Body b;
    b.turn(2, skel::about(0, 0, 1, 0));
    const Body was = b;
    kbl::Sizes s;
    legs(s, 0.75f);
    kbl::apply_lengths(b.pose(), s, false);
    check(!std::memcmp(b.places + 4, was.places + 4, 3 * sizeof(float)), "sitting: the hips stay where the game put them");
    check(near(b.places[3 * 4], 0.42f * 0.75f), "sitting: the legs still have their length");
}

// On the way down into a chair, or up again, the hips go there without a jump.
void hips_part_of_the_way() {
    const float rest = Body{}.places[1 * 4 + 1];
    float at[3];
    for (int i = 0; i < 3; ++i) {
        Body b;
        kbl::Sizes s;
        legs(s, 1.3f);
        kbl::apply_lengths(b.pose(), s, i * 0.5f);
        at[i] = b.places[1 * 4 + 1];
    }
    check(at[0] == rest && at[2] > rest + 0.1f && near(at[1], (at[0] + at[2]) / 2), "half way is half way");
}

// A roll: the feet are over the hips. Longer legs must not push the body into the ground.
void upside_down_the_hips_stay() {
    Body b;
    b.turn(1, skel::about(1, 0, 0, 180));
    const float hips = b.places[1 * 4 + 1];
    check(toe_y(b, 5) > hips && toe_y(b, 9) > hips, "both feet are over the hips");
    kbl::Sizes s;
    legs(s, 1.3f);
    kbl::apply_lengths(b.pose(), s, 1);
    check(near(b.places[1 * 4 + 1], hips), "the hips stay where the roll has them");
}

void arm_keeps_its_axes_square() {
    Body b;
    b.turn(41, skel::about(0, 0, 1, 37));  // the elbow, at an angle that leaves no bone on a model axis
    kbl::Sizes s;
    for (uint32_t j : {40u, 41u, 42u, 43u, 44u, 45u}) s.set(j, 1, 1.3f);
    kbl::apply_lengths(b.pose(), s, true);
    auto m = skel::matrices(b);
    kbl::Thickness t;
    check(kbl::thickness_of(s, kbl::kJoints, nullptr, t), "a thickness is a change");
    const auto before = m;
    kbl::thicken(m[0].m, t);
    for (uint32_t j : {40u, 41u, 44u, 45u}) check(skel::shear(m[j]) < 1e-4f, "the thick arm's axes stay square");
    check(near(skel::len(m[44].row(0)), 1.f) && near(skel::len(m[44].row(1)), 1.3f) && near(skel::len(m[44].row(2)), 1.3f),
          "a limb thickens across, not along");
    check(skel::distance(m[44].row(3), before[44].row(3)) < 1e-6f, "the place row stays");
    check(near(skel::len(m[43].row(1)), 1.3f) && near(skel::len(m[46].row(1)), 1.f), "nothing is inherited");
    // shoulders (and the head) take all three axes
    kbl::Sizes round;
    round.set(39, 1, 1.2f);
    check(kbl::thickness_of(round, kbl::kJoints, nullptr, t), "thickness of a shoulder");
    m = skel::matrices(b);
    kbl::thicken(m[0].m, t);
    check(near(skel::len(m[39].row(0)), 1.2f) && near(skel::len(m[39].row(2)), 1.2f), "a shoulder thickens all round");
}

void head_is_one_block() {
    Body b;
    const auto was = skel::matrices(b);
    kbl::Sizes s;
    for (uint32_t j = 17; j <= 38; ++j) s.set(j, 1.15f, 1.15f);
    kbl::apply_lengths(b.pose(), s, true);
    const auto now = skel::matrices(b);
    check(skel::distance(now[17].row(3), was[17].row(3)) < 1e-5f && skel::distance(now[16].row(3), was[16].row(3)) < 1e-5f,
          "the head stays on the neck");
    for (uint32_t j : {20u, 24u, 25u, 33u}) {
        const float a = skel::distance(was[j].row(3), was[17].row(3)), c = skel::distance(now[j].row(3), now[17].row(3));
        check(near(c, a * 1.15f, 1e-5f), "the jaw and the eyes move out with the head");
    }
    // one factor along the head and one across it, about the head, whatever the face bones' own turns are
    Body tall;
    kbl::Sizes long_only;
    long_only.set(17, 1.4f, 1);
    kbl::apply_lengths(tall.pose(), long_only, true);
    const auto t = skel::matrices(tall);
    const float along_was = skel::dot({was[25].m[12] - was[17].m[12], was[25].m[13] - was[17].m[13], was[25].m[14] - was[17].m[14]},
                                      was[17].row(0));
    const float along_now =
        skel::dot({t[25].m[12] - t[17].m[12], t[25].m[13] - t[17].m[13], t[25].m[14] - t[17].m[14]}, t[17].row(0));
    check(near(along_now, along_was * 1.4f, 1e-5f), "a longer head is longer along the head bone");
}

void own_bones_under_the_head() {
    kbl::Sizes s;
    for (uint32_t j = 17; j <= 38; ++j) s.set(j, 1, 1.5f);
    s.set(1, 1, 2.f);
    // 102 under a face bone, 103 under 102, 104 on the hips
    const uint16_t parents[3] = {22, 102, 1};
    kbl::Thickness t;
    check(kbl::thickness_of(s, kbl::kJoints + 3, parents, t), "a set's pose");
    check(t.factor[102] == 1.5f && t.factor[103] == 1.5f && t.round[103], "own bones under the head take the head's factor");
    check(t.factor[104] == 1.f && t.factor[1] == 2.f, "own bones elsewhere stay");
    check(!kbl::thickness_of(s, kbl::kJoints + 3, nullptr, t), "a set's pose without its parents is left alone");
}

void refused_factors() {
    kbl::Sizes s;
    check(!s.set(0, 2, 2) && !s.set(102, 2, 2), "joint 0 and joints after the player's take no factor");
    check(!s.set(5, 0, 1) && !s.set(5, 1, -1) && !s.set(5, std::numeric_limits<float>::quiet_NaN(), 1), "factors are over 0");
    check(!s.set(5, 1e30f, 1) && !s.set(5, 1, std::numeric_limits<float>::infinity()), "and no more than any body has");
    check(!s.any(), "a refused factor changes nothing");
}

}  // namespace

int main() {
    all_one_is_the_games_pose();
    feet_stay_on_the_ground();
    sitting_leaves_the_hips();
    hips_part_of_the_way();
    upside_down_the_hips_stay();
    arm_keeps_its_axes_square();
    head_is_one_block();
    own_bones_under_the_head();
    refused_factors();
    if (g_fail) {
        std::fprintf(stderr, "body_proportions_test: %d failed\n", g_fail);
        return 1;
    }
    std::puts("body_proportions_test: ok");
    return 0;
}
