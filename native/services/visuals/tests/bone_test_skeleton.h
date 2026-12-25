// SPDX-License-Identifier: MIT
// A stand-in for the player character's skeleton in the bone layer's host tests: the chains the code knows (legs, spine,
// head, arms) with round made-up places, X along each bone as the game's skeleton has it, and a matrix builder that
// composes like the game's (rows are the joint's axes times its size, then its place; child times parent).
#pragma once
#include <cmath>
#include <cstdint>
#include <vector>

#include "body_proportions_core.h"

namespace skel {

constexpr uint32_t kN = kbl::kJoints;

inline kbc::Quat about(float x, float y, float z, float degrees) {
    const float half = degrees * 3.14159265358979f / 360.f, s = std::sin(half);
    return {x * s, y * s, z * s, std::cos(half)};
}

struct Body {
    uint16_t parents[kN];
    float turns[kN * 4], places[kN * 4], sizes[kN * 4];

    kbl::Pose pose() { return {turns, places, sizes, parents}; }
    void turn(uint32_t j, const kbc::Quat& q) { turns[j * 4] = q.x, turns[j * 4 + 1] = q.y, turns[j * 4 + 2] = q.z, turns[j * 4 + 3] = q.w; }
    void place(uint32_t j, float x, float y, float z) { places[j * 4] = x, places[j * 4 + 1] = y, places[j * 4 + 2] = z, places[j * 4 + 3] = 0; }
    void bone(uint32_t j, uint32_t parent, float x, float y = 0, float z = 0, const kbc::Quat& q = {}) {
        parents[j] = static_cast<uint16_t>(parent);
        place(j, x, y, z);
        turn(j, q);
    }

    Body() {
        for (uint32_t j = 0; j < kN; ++j) {
            bone(j, 0, 0.01f, 0.02f, 0.03f);
            for (int i = 0; i < 4; ++i) sizes[j * 4 + i] = i < 3 ? 1.f : 0.f;
        }
        parents[0] = 0xffff;
        place(0, 0, 0, 0);
        bone(1, 0, 0, 1.0f, 0);  // the pelvis
        // legs: hip, knee, ankle, toe; the thigh's X points down
        for (uint32_t first : {2u, 6u}) {
            bone(first, 1, first == 2 ? 0.1f : -0.1f, -0.04f, 0, about(0, 0, 1, -90));
            bone(first + 1, first, 0.42f);
            bone(first + 2, first + 1, 0.42f);
            bone(first + 3, first + 2, 0.09f, 0, 0.12f);
        }
        // spine up to the chest (15), neck (16), head (17) and its bones; X points up
        bone(10, 1, 0, 0.1f, 0, about(0, 0, 1, 90));
        for (uint32_t j = 11; j <= 16; ++j) bone(j, j - 1, 0.08f);
        bone(17, 16, 0.1f);
        for (uint32_t j = 18; j <= 38; ++j) bone(j, 17, 0.02f * (j % 4), 0.03f, 0.01f * (j % 3), about(0, 1, 0, float(j)));
        bone(20, 17, 0.02f, 0.09f, 0);      // the jaw
        bone(25, 24, 0.03f, 0.02f, 0.01f);  // an eye, under another face bone
        // arms: shoulder, upper arm, forearm, wrist, hand, a finger; X points out
        for (uint32_t side = 0; side < 2; ++side) {
            const uint32_t shoulder = side ? 69 : 39, upper = side ? 70 : 40, hand = side ? 74 : 44;
            const float out = side ? -1.f : 1.f;
            bone(shoulder, 15, 0.02f, 0, out * 0.05f, about(0, 1, 0, -90 * out));
            bone(upper, shoulder, 0.12f);
            bone(upper + 1, upper, 0.28f);
            bone(upper + 2, upper + 1, 0.13f);
            bone(upper + 3, upper + 2, 0.13f);
            bone(hand, upper + 3, 0.04f);
            bone(hand + 1, hand, 0.08f, 0.03f, 0);
            bone(hand + 2, hand + 1, 0.04f);
        }
    }
};

struct Matrix {
    float m[16];  // rows: x axis, y axis, z axis, place
    kbc::Vec3 row(int r) const { return {m[r * 4], m[r * 4 + 1], m[r * 4 + 2]}; }
};

// Child times parent, parents first.
inline std::vector<Matrix> matrices(const Body& b) {
    std::vector<Matrix> out(kN);
    for (uint32_t j = 0; j < kN; ++j) {
        const float* q = b.turns + j * 4;
        Matrix local{};
        for (int a = 0; a < 3; ++a) {
            const kbc::Vec3 axis = kbl::rotate({q[0], q[1], q[2], q[3]}, {a == 0 ? 1.f : 0.f, a == 1 ? 1.f : 0.f, a == 2 ? 1.f : 0.f});
            const float s = b.sizes[j * 4 + a];
            local.m[a * 4] = axis.x * s, local.m[a * 4 + 1] = axis.y * s, local.m[a * 4 + 2] = axis.z * s;
        }
        for (int i = 0; i < 3; ++i) local.m[12 + i] = b.places[j * 4 + i];
        local.m[15] = 1;
        if (b.parents[j] >= j) {
            out[j] = local;
            continue;
        }
        const Matrix& p = out[b.parents[j]];
        for (int r = 0; r < 4; ++r)
            for (int c = 0; c < 4; ++c) {
                float v = 0;
                for (int k = 0; k < 3; ++k) v += local.m[r * 4 + k] * p.m[k * 4 + c];
                if (r == 3) v += p.m[12 + c];
                out[j].m[r * 4 + c] = v;
            }
    }
    return out;
}

inline float dot(const kbc::Vec3& a, const kbc::Vec3& b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
inline float len(const kbc::Vec3& a) { return std::sqrt(dot(a, a)); }
inline float distance(const kbc::Vec3& a, const kbc::Vec3& b) { return len({a.x - b.x, a.y - b.y, a.z - b.z}); }
// How far from square a joint's axes are: the largest cosine between two of them.
inline float shear(const Matrix& m) {
    float worst = 0;
    for (int a = 0; a < 3; ++a)
        for (int b = a + 1; b < 3; ++b) {
            const float c = std::fabs(dot(m.row(a), m.row(b))) / (len(m.row(a)) * len(m.row(b)));
            if (c > worst) worst = c;
        }
    return worst;
}

}  // namespace skel
