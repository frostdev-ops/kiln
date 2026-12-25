// SPDX-License-Identifier: MIT
// What the two sides hand each other for bones, byte for byte, read as the native structs: data/bone_rows.txt has the rows one
// character's clips, turns and sizes make (values: data/make_bone_rows.py; the managed side writes them in BoneSeamTests.cs),
// data/bone_drawn_rows.txt where a bone was drawn, which the managed side reads (BoneRowBytesTests.cs).
#undef NDEBUG
#include <cassert>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <map>
#include <string>
#include <vector>

#include "bone_layer_core.h"
#include "own_pose_core.h"
#include "services/kiln_own_bones.h"

namespace {
std::map<std::string, std::string> g_rows;

template <class T>
std::vector<T> rows(const std::string& kind, size_t count) {
    const std::string& hex = g_rows.at(kind);
    assert(hex.size() == 2 * count * sizeof(T));
    std::vector<uint8_t> bytes;
    for (size_t i = 0; i < hex.size(); i += 2) bytes.push_back(static_cast<uint8_t>(std::stoi(hex.substr(i, 2), nullptr, 16)));
    std::vector<T> v(count);
    std::memcpy(v.data(), bytes.data(), bytes.size());
    return v;
}
bool are(const float* v, std::initializer_list<float> want) {
    for (float w : want)
        if (*v++ != w) return false;
    return true;
}
bool near(float a, float b) { return std::fabs(a - b) < 1e-5f; }
uint32_t number(const char* full) {
    uint32_t h = 0x811c9dc5u;
    for (; *full; ++full) h = (h ^ static_cast<uint8_t>(*full)) * 0x01000193u;
    return h;
}

// m:both at half weight and twice its speed, faded in over a second since 1000 ms, stopped at 1250 with half a second to fade
template <class Clip>
void both(const Clip& r, int32_t order) {
    assert(r.clip == number("m:both") && r.order == order && r.weight == 0.5f && r.speed == 2 && std::isnan(r.place) && r.fade_in == 1 &&
           r.fade_out == 0.5f && r.start_ms == 1000 && r.end_ms == 1250);
    // a quarter of the way in when it was stopped, half of that left a quarter of a second later
    assert(near(kbc::fade_of(1250, r.start_ms, 0, r.fade_in, r.fade_out), 0.25f));
    assert(near(kbc::fade_of(1500, r.start_ms, r.end_ms, r.fade_in, r.fade_out), 0.125f));
}
template <class Turn>
void turn(const Turn& r, uint32_t set, uint16_t joint, uint32_t flags, float weight, std::initializer_list<float> by,
          std::initializer_list<float> offset, std::initializer_list<float> scale) {
    assert(r.set == set && r.joint == joint && r.flags == flags && r.order == 0 && r.weight == weight && are(r.turn, by) &&
           are(r.offset, offset) && are(r.scale, scale));
}
}  // namespace

int main(int argc, char** argv) {
    assert(argc == 3);
    for (int i = 1; i < argc; ++i) {
        std::ifstream file(argv[i]);
        for (std::string kind, hex; file >> kind >> hex;) g_rows[kind] = hex;
    }
    assert(g_rows.size() == 7);
    const auto playing = rows<KilnBoneClipRow>("player.playing", 2);
    assert(playing[0].clip == number("m:walk") && playing[0].order == 0 && playing[0].weight == 1 && playing[0].speed == 1 &&
           playing[0].place == 0.25f && playing[0].fade_in == 0.2f && playing[0].start_ms == 1000 && playing[0].end_ms == 0);
    both(playing[1], 1);
    both(rows<KilnOwnBonesClip>("own.playing", 1)[0], 0);
    const auto player = rows<KilnBoneTurnRow>("player.turns", 1)[0];
    turn(player, 0, 17, KILN_BONE_TURN, 0.5f, {0, 0.6f, 0, 0.8f}, {0, 0, 0}, {1, 1, 1});
    turn(rows<KilnOwnBonesTurn>("own.turns", 1)[0], number("m:frill"), 103, KILN_OWN_BONES_PLACE | KILN_OWN_BONES_SIZE | KILN_OWN_BONES_REPLACES,
         1, {0, 0, 0, 1}, {1, 2, 3}, {2, 2, 2});
    assert(kbl::usable(playing[0]) && kbl::usable(playing[1]) && kbl::usable(player));
    const auto sizes = rows<KilnBoneSizeRow>("player.proportions", 6);
    kbl::Sizes legs;
    for (size_t i = 0; i < 6; ++i) {
        assert(sizes[i].joint == (i < 3 ? 2 + i : 3 + i) && sizes[i].length == 0.75f && sizes[i].thickness == 1.3f);
        assert(legs.set(sizes[i].joint, sizes[i].length, sizes[i].thickness));
    }

    const auto own = rows<KilnOwnBonesDrawn>("own_drawn", 1)[0];
    assert(own.size == sizeof own && own.position[0] == 1000.5 && own.position[1] == 9 && own.position[2] == -2 &&
           are(own.rotation, {0, 0, 0.6f, 0.8f}) && are(own.local_position, {1, 2, 3}) && are(own.local_rotation, {0.6f, 0, 0, 0.8f}) &&
           are(own.local_scale, {4, 5, 6}));
    const auto drawn = rows<KilnBoneDrawn>("player_drawn", 1)[0];
    assert(drawn.world[0] == 1000.5 && drawn.world[1] == 9 && drawn.world[2] == -2 && are(drawn.rotation, {0, 0, 0.6f, 0.8f}) &&
           are(drawn.local_position, {1, 2, 3}) && are(drawn.local_rotation, {0.6f, 0, 0, 0.8f}) && are(drawn.local_scale, {4, 5, 6}));

    // the same turn as System.Numerics has it, and two after another
    const kbc::Quat q{0, 0, 0.6f, 0.8f}, over{0.6f, 0, 0, 0.8f};
    const kbc::Vec3 x = kbl::rotate(q, {1, 0, 0}), both = kbl::rotate(kbc::mul(over, q), {1, 0, 0}), same = kop::Table::rotate(q, {1, 0, 0});
    assert(near(x.x, 0.28f) && near(x.y, 0.96f) && near(same.x, x.x) && near(same.y, x.y));
    assert(near(both.x, 0.28f) && near(both.y, 0.2688f) && near(both.z, 0.9216f));
    std::puts("bone_rows_test: PASS");
}
