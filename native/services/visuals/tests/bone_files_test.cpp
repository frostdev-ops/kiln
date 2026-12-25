// SPDX-License-Identifier: MIT
// The two readers of mods' bone files (.kbones, .kbclip) over files the cook wrote (cooked_bones.py), and then over those
// files broken at random for argv[3] seconds: whatever is in a file, nothing is read or written past it, no index leaves its
// table and no number that is none comes out. Built under ASan and UBSan. A failure prints the seed: argv[4] starts there.
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <iterator>
#include <limits>
#include <memory>
#include <random>
#include <vector>

#include "own_pose_core.h"

namespace {

using Bytes = std::vector<uint8_t>;

int g_fail = 0;
void check(bool ok, const char* msg) {
    if (!ok) std::fprintf(stderr, "FAIL: %s\n", msg), ++g_fail;
}
bool near(float a, float b, float eps = 1e-3f) { return std::fabs(a - b) <= eps; }

Bytes file(const char* path) {
    std::ifstream in(path, std::ios::binary);
    return {std::istreambuf_iterator<char>(in), {}};
}

// ---- what the cook wrote is what is read ----
void reads_the_cooks(const Bytes& kbones, const Bytes& kbclip) {
    kop::Set s;
    const char* why = nullptr;
    check(kop::Set::parse(kbones.data(), kbones.size(), s, &why), why ? why : "the cook's set");
    check(s.number == 0x12345678 && s.own() == 3 && !s.swings_only, "the set's number and bones");
    if (s.own() == 3) {
        check(s.parents[0] == 17 && s.parents[1] == 102 && s.parents[2] == 103 && !s.swings[0] && !s.swings[1] && s.swings[2],
              "what hangs on what, and what swings");
        check(near(s.rest[0].place[1], 0.1f) && near(s.rest[1].place[0], 0.2f) && near(s.rest[1].turn[2], 0.70711f) &&
                  near(s.rest[1].turn[3], 0.70711f) && s.rest[2].size[1] == 1,
              "the bones at rest");
    }
    kbc::Clip c;
    check(kbc::Clip::parse(kbclip.data(), kbclip.size(), c, &why), why ? why : "the cook's clip");
    check(c.frames == 31 && c.fps == 30 && c.loops() && c.length() == 1 && !std::memcmp(c.set_skeleton, s.skeleton.data(), 16),
          "the clip's head, and its set is that set");
    check(c.tracks.size() == 2 && c.keeps.size() == 1 && c.keeps[0] == 39, "its tables");
    if (c.tracks.size() != 2) return;
    const kbc::Value head = c.sample(c.tracks[0], c.at(0.5)), first = c.sample(c.tracks[1], c.at(0.5));
    check(c.tracks[0].joint == 17 && head.channels == kbc::kTurn && near(head.turn.z, std::sin(3.14159265f / 8)), "45 degrees half way");
    check(c.tracks[1].joint == 102 && c.tracks[1].weight == 0.5f && near(first.place.y, 0.5f) && near(first.size.x, 1.5f),
          "the own bone half way");
}

// ---- and broken ones ----
bool usable(const kbc::Quat& q) { return near(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w, 1); }
bool usable(const kbc::Vec3& v) { return std::fabs(v.x) <= 1001 && std::fabs(v.y) <= 1001 && std::fabs(v.z) <= 1001; }

bool runs(const kbc::Clip& c) {
    constexpr float inf = std::numeric_limits<float>::infinity(), nan = std::numeric_limits<float>::quiet_NaN();
    constexpr int64_t last = std::numeric_limits<int64_t>::max();
    bool ok = true;
    for (const kbc::Track& t : c.tracks)
        for (const kbc::Frame& f : {c.at(0), c.at(0.37), c.at(-5), c.at(1e300), c.at(inf), c.held(0.99f), c.held(nan), c.held(inf),
                                    kbc::frame_of(c, last, -last, 1e38f, nan), kbc::frame_of(c, 5, last, -1e38f, nan)}) {
            const kbc::Value v = c.sample(t, f);
            ok = ok && usable(v.turn) && usable(v.place) && usable(v.size);
        }
    return ok && std::isfinite(kbc::fade_of(last, -last, 1, 1e-30f, 1e-30f)) && std::isfinite(kbc::fade_of(-last, last, last, 1, 1));
}

bool runs(const std::shared_ptr<const kop::Set>& s, const kop::Clips& clips) {
    std::vector<kop::Joint> game(kop::kGameJoints, kop::Joint{{0, 0, 0, 1}, {}, {1, 1, 1, 0}}), out;
    std::vector<kop::TurnRow> turns;
    for (uint16_t j : {uint16_t{0}, uint16_t{102}, uint16_t{254}, uint16_t{255}, uint16_t{65535}})
        turns.push_back({s->number, j, kbc::kTurn | kbc::kPlace | kbc::kSize, 0, 1, {0, 0, 1, 1}, {1000, -1000, 0}, {1000, 0, 1}});
    kop::build(game.data(), *s, clips, {{1, 0, 1, 1, std::nanf(""), 0, 0, 0, 0}}, turns, 370, out);
    if (out.size() != kop::kGameJoints + s->own()) return false;
    for (size_t i = 0; i < out.size(); ++i) {
        if (i >= kop::kGameJoints && s->parents[i - kop::kGameJoints] >= i) return false;
        for (int k = 0; k < 4; ++k)
            if (!std::isfinite(out[i].turn[k]) || !std::isfinite(out[i].place[k]) || !std::isfinite(out[i].size[k])) return false;
    }
    return true;
}

Bytes broken(const Bytes& from, std::mt19937_64& any) {
    Bytes b = from;
    static const uint32_t odd[] = {0, 1, 0x7f, 0x80, 0xff, 0x7fff, 0x8000, 0xffff, 0x7fffffff, 0x80000000, 0xffffffff, 0xfffffffc,
                                   0x7f800000, 0xff800000, 0x7fc00000, 0x7f7fffff, 1, 102, 103, 153, 154, 254, 255, 256};
    for (uint64_t n = 1 + any() % 4; n && !b.empty(); --n) {
        // half of the time in the head and the tables, where the counts and offsets are
        const size_t at = any() % 2 ? any() % b.size() : any() % std::min<size_t>(b.size(), 200);
        const uint32_t v = odd[any() % std::size(odd)];
        switch (any() % 6) {
            case 0: b[at] ^= static_cast<uint8_t>(1u << any() % 8); break;
            case 1: b[at] = static_cast<uint8_t>(any()); break;
            case 2: std::memcpy(b.data() + at, &v, std::min<size_t>(2, b.size() - at)); break;
            case 3: std::memcpy(b.data() + at, &v, std::min<size_t>(4, b.size() - at)); break;
            case 4: b.resize(any() % (b.size() + 1)); break;
            default: b.insert(b.begin() + static_cast<ptrdiff_t>(at), any() % 64, static_cast<uint8_t>(any())); break;
        }
    }
    b.shrink_to_fit();  // the end of the file is the end of the allocation
    return b;
}

}  // namespace

int main(int argc, char** argv) {
    if (argc < 4) return 2;
    const Bytes kbones = file(argv[1]), kbclip = file(argv[2]);
    reads_the_cooks(kbones, kbclip);
    const auto until = std::chrono::steady_clock::now() + std::chrono::seconds(std::atoi(argv[3]));
    uint64_t seed = argc > 4 ? std::strtoull(argv[4], nullptr, 0) : std::random_device{}(), rounds = 0, sets = 0, clips = 0;
    for (; !g_fail && std::chrono::steady_clock::now() < until; ++seed, ++rounds) {
        std::mt19937_64 any(seed);
        const char* why = nullptr;
        kop::Clips known;
        auto clip = std::make_shared<kbc::Clip>();
        const Bytes c = broken(kbclip, any), s = broken(kbones, any);
        const bool is_clip = kbc::Clip::parse(c.data(), c.size(), *clip, &why);
        check(is_clip || why, "a refusal has a reason");
        if (is_clip) ++clips, check(runs(*clip), "a clip that was taken gives usable numbers"), known[1] = clip;
        auto set = std::make_shared<kop::Set>();
        why = nullptr;
        const bool is_set = kop::Set::parse(s.data(), s.size(), *set, &why);
        check(is_set || why, "a refusal has a reason");
        if (is_set) ++sets, check(runs(set, known), "a set that was taken gives usable numbers");
        if (g_fail) std::fprintf(stderr, "  seed %llu\n", static_cast<unsigned long long>(seed));
    }
    if (g_fail) return 1;
    std::printf("bone_files_test: PASS (%llu broken pairs, of which %llu sets and %llu clips were still readable)\n",
                static_cast<unsigned long long>(rounds), static_cast<unsigned long long>(sets), static_cast<unsigned long long>(clips));
}
