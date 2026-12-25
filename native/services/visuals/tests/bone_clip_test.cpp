// SPDX-License-Identifier: MIT
// Host unit tests for bone_clip_core.h: the .kbclip reader refuses every cut, wrong or lying file, and the sampled and blended
// bones are what the file says. Built under ASan and UBSan, so a read past the file is a failure and not luck.
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <limits>
#include <string>
#include <vector>

#include "bone_clip_core.h"

namespace {

int g_fail = 0;

void check(bool ok, const char* msg) {
    if (!ok) {
        std::fprintf(stderr, "FAIL: %s\n", msg);
        ++g_fail;
    }
}

bool near(float a, float b, float eps = 1e-4f) { return std::fabs(a - b) <= eps; }

void put16(std::vector<uint8_t>& v, uint16_t x) { v.push_back(x & 0xff), v.push_back(x >> 8); }
void put32(std::vector<uint8_t>& v, uint32_t x) { put16(v, x & 0xffff), put16(v, x >> 16); }
void putf(std::vector<uint8_t>& v, float f) {
    uint32_t u;
    std::memcpy(&u, &f, 4);
    put32(v, u);
}

// A clip as the cook writes it. Frames of each track: turns about z by `degrees[f]`, places (f, 2f, 3f), sizes (1+f, 1, 1).
struct Made {
    struct T {
        uint16_t joint;
        uint8_t channels;
        float weight;
        std::vector<float> degrees;
    };
    uint16_t version = 1, fps = 30, frames = 3, flags = kbc::kLoops | kbc::kMovesOwnBones;
    float seconds = 2.f / 30.f;
    bool set = true;
    std::vector<T> tracks;
    std::vector<uint16_t> keeps;

    std::vector<uint8_t> bytes() const {
        std::vector<uint8_t> v{'K', 'B', 'C', '1'};
        put16(v, version), put16(v, fps), put16(v, frames), put16(v, static_cast<uint16_t>(tracks.size()));
        put16(v, static_cast<uint16_t>(keeps.size())), put16(v, flags), putf(v, seconds);
        for (int i = 0; i < 16; ++i) v.push_back(set ? static_cast<uint8_t>(i + 1) : 0);
        const size_t table = v.size();
        v.resize(v.size() + tracks.size() * 12);
        for (uint16_t j : keeps) put16(v, j);
        while (v.size() % 4) v.push_back(0);
        for (size_t i = 0; i < tracks.size(); ++i) {
            const T& t = tracks[i];
            const uint32_t offset = static_cast<uint32_t>(v.size());
            std::vector<uint8_t> row;
            put16(row, t.joint), row.push_back(t.channels), row.push_back(0), putf(row, t.weight), put32(row, offset);
            std::memcpy(v.data() + table + i * 12, row.data(), 12);
            if (t.channels & kbc::kTurn)
                for (uint16_t f = 0; f < frames; ++f) {
                    const float half = t.degrees[f] * 3.14159265f / 360.f;
                    put16(v, 0), put16(v, 0);
                    put16(v, static_cast<uint16_t>(static_cast<int16_t>(std::lround(std::sin(half) * 32767))));
                    put16(v, static_cast<uint16_t>(static_cast<int16_t>(std::lround(std::cos(half) * 32767))));
                }
            if (t.channels & kbc::kPlace)
                for (uint16_t f = 0; f < frames; ++f) putf(v, f), putf(v, 2.f * f), putf(v, 3.f * f);
            if (t.channels & kbc::kSize)
                for (uint16_t f = 0; f < frames; ++f) putf(v, 1.f + f), putf(v, 1), putf(v, 1);
        }
        return v;
    }
};

Made sample_clip() {
    Made m;
    m.tracks = {{102, kbc::kTurn | kbc::kPlace | kbc::kSize, 1.f, {0, 30, 60}}, {103, kbc::kPlace, 0.5f, {0, 0, 0}},
                {3, kbc::kTurn, 0.25f, {10, 20, 30}}};
    m.keeps = {10, 11, 12};
    return m;
}

float degrees_of(const kbc::Quat& q) { return 2 * std::atan2(q.z, q.w) * 180.f / 3.14159265f; }

bool parses(const std::vector<uint8_t>& v) {
    kbc::Clip c;
    const char* why = nullptr;
    const bool ok = kbc::Clip::parse(v.data(), v.size(), c, &why);
    check(ok == !why, "a refusal has a reason and only a refusal");
    return ok;
}

void reads_what_it_says() {
    const std::vector<uint8_t> v = sample_clip().bytes();
    kbc::Clip c;
    const char* why = nullptr;
    check(kbc::Clip::parse(v.data(), v.size(), c, &why), why ? why : "parses");
    check(c.fps == 30 && c.frames == 3 && c.loops() && c.has_set() && c.set_skeleton[15] == 16, "header");
    check(c.tracks.size() == 3 && c.tracks[1].joint == 103 && c.tracks[1].weight == 0.5f && c.keeps.size() == 3 && c.keeps[2] == 12,
          "tables");
    check(near(c.length(), 2.f / 30.f), "length");

    // half way between frame 1 and 2
    const kbc::Frame f = c.at(1.5 / 30.0);
    check(f.a == 1 && f.b == 2 && near(f.t, 0.5f), "frame");
    const kbc::Value a = c.sample(c.tracks[0], f);
    check(a.channels == 7 && near(degrees_of(a.turn), 45, 0.01f), "turn half way");
    check(near(a.place.x, 1.5f) && near(a.place.y, 3) && near(a.place.z, 4.5f) && near(a.size.x, 2.5f) && a.size.y == 1,
          "place and size half way: each channel after the one before");
    const kbc::Value b = c.sample(c.tracks[1], f);
    check(b.channels == kbc::kPlace && near(b.place.x, 1.5f) && b.size.x == 1, "a track with a place alone");
    check(near(degrees_of(c.sample(c.tracks[2], f).turn), 25, 0.01f), "a track with a turn alone");

    // The bytes are the clip's own.
    std::vector<uint8_t> gone = v;
    check(kbc::Clip::parse(gone.data(), gone.size(), c, &why), "again");
    std::fill(gone.begin(), gone.end(), 0xff);
    check(near(c.sample(c.tracks[0], f).place.x, 1.5f), "parse keeps its own copy");
}

void refuses() {
    const Made good = sample_clip();
    const std::vector<uint8_t> v = good.bytes();
    check(parses(v), "the whole file");
    // cut at every length: each prefix has its own allocation, so ASan sees a read past it
    for (size_t n = 0; n < v.size(); ++n)
        if (parses(std::vector<uint8_t>(v.begin(), v.begin() + static_cast<ptrdiff_t>(n)))) {
            check(false, "a cut file parsed");
            std::fprintf(stderr, "  at %zu of %zu bytes\n", n, v.size());
            break;
        }
    kbc::Clip c;
    const char* why = nullptr;
    check(!kbc::Clip::parse(nullptr, 100, c, &why), "no data");

    auto patched = [&](size_t at, std::vector<uint8_t> with) {
        std::vector<uint8_t> b = v;
        std::memcpy(b.data() + at, with.data(), with.size());
        return b;
    };
    auto word = [](uint32_t x) {
        std::vector<uint8_t> b;
        put32(b, x);
        return b;
    };
    auto value = [&](float x) {
        uint32_t u;
        std::memcpy(&u, &x, 4);
        return word(u);
    };
    check(!parses(patched(0, {'K', 'B', 'N', '1'})), "another magic");
    for (uint16_t version : {0, 2, 0x100, 0xffff}) {
        Made m = good;
        m.version = version;
        check(!parses(m.bytes()), "another version");
    }
    check(!parses(patched(6, {0, 0})), "no frame rate");
    check(!parses(patched(8, {0, 0})), "no frame");
    check(!parses(patched(8, {0xff, 0xff})), "more frames than the file holds");
    check(!parses(patched(10, {0xff, 0xff})), "tracks past the end");
    check(!parses(patched(12, {0xff, 0xff})), "keeps past the end");
    check(!parses(patched(14, {0xff, 0})), "unknown flags");
    check(!parses(patched(16, value(std::nanf("")))), "no length");
    check(!parses(patched(16, value(-1))), "a length under zero");

    const size_t track = kbc::kHeaderBytes;  // the first track's row
    check(!parses(patched(track, {0xff, 0})), "joint 255");
    check(!parses(patched(track, {103, 0})), "two tracks on one joint");
    check(!parses(patched(track + 2, {0})), "no channel");
    check(!parses(patched(track + 2, {8})), "an unknown channel");
    check(!parses(patched(track + 3, {1})), "the spare byte");
    check(!parses(patched(track + 4, value(1.5f))), "weight over 1");
    check(!parses(patched(track + 4, value(std::nanf("")))), "no weight");
    for (uint32_t offset : {0u, 4u, 36u, static_cast<uint32_t>(v.size()), static_cast<uint32_t>(v.size() - 4), 0xfffffffcu, 0xffffffffu})
        check(!parses(patched(track + 8, word(offset))), "an offset outside the frames");
    check(!parses(patched(kbc::kHeaderBytes + 3 * 12, {102, 0})), "a keep that isn't a player bone");

    uint32_t first;
    std::memcpy(&first, v.data() + track + 8, 4);
    check(!parses(patched(first, {0, 0, 0, 0, 0, 0, 0, 0})), "a turn of all zeros");
    check(!parses(patched(first + 3 * 8, value(std::numeric_limits<float>::infinity()))), "an endless place");
    check(!parses(patched(first + 3 * 8 + 3 * 12, value(1e9f))), "a size out of all proportion");

    // without a set the file moves player bones only
    Made m = good;
    m.set = false;
    check(!parses(m.bytes()), "an own joint without a set");
    m.tracks = {good.tracks[2]};
    check(parses(m.bytes()), "player joints without a set");

    Made big = good;
    big.frames = 1;
    big.tracks = {{102, kbc::kTurn, 1.f, {0}}};
    check(parses(big.bytes()), "one frame");
}

void time_and_frames() {
    Made m = sample_clip();
    kbc::Clip c;
    const char* why = nullptr;
    auto read = [&](const Made& made) {
        const std::vector<uint8_t> v = made.bytes();
        check(kbc::Clip::parse(v.data(), v.size(), c, &why), "parses");
    };
    // frames 0, 30, 60 degrees; length 2/30: the last frame is the end and wraps to the first
    read(m);
    check(near(c.at(2.0 / 30).t, 0) && c.at(2.0 / 30).a == 0, "a loop that ends on its last frame starts over");
    check(c.at(2.5 / 30).a == 0 && near(c.at(2.5 / 30).t, 0.5f), "wrapped");
    check(c.at(-0.5 / 30).a == 1 && near(c.at(-0.5 / 30).t, 0.5f), "backwards");
    check(c.at(std::nan("")).a == 0, "no time");
    // a length past the last frame: the time between is a blend back to the first
    m.seconds = 3.f / 30;
    read(m);
    const kbc::Frame back = c.at(2.5 / 30);
    check(back.a == 2 && back.b == 0 && near(back.t, 0.5f), "blends back to the first frame");
    check(near(degrees_of(c.sample(c.tracks[0], back).turn), 30, 0.01f), "half way from 60 back to 0");
    m.flags = kbc::kMovesOwnBones;  // no loop: the ends hold
    read(m);
    check(c.at(100).a == 2 && c.at(100).b == 2 && c.at(-1).a == 0 && c.at(-1).t == 0, "held at the ends");
    check(c.held(0).a == 0 && c.held(1).a == 2 && c.held(2).a == 2 && c.held(-1).a == 0, "a place beyond the ends");
    check(c.held(0.75f).a == 1 && near(c.held(0.75f).t, 0.5f), "three quarters");
    check(c.held(std::nanf("")).a == 0, "no place");
    // a row: held, or running from its start at its speed
    check(kbc::frame_of(c, 5000, 0, 1, 1).a == 2, "a held row ignores the clock");
    const kbc::Frame run = kbc::frame_of(c, 1050, 1000, 0.5f, std::nanf(""));
    check(run.a == 0 && near(run.t, 0.75f), "50 ms at half speed");
}

void weights() {
    check(kbc::fade_of(100, 0, 0, 0.2f, 0.2f) == 0.5f, "fading in");
    check(kbc::fade_of(1000, 0, 0, 0.2f, 0.2f) == 1.f && kbc::fade_of(0, 0, 0, 0, 0) == 1.f, "in");
    check(near(kbc::fade_of(1100, 0, 1000, 0.2f, 0.2f), 0.5f), "fading out");
    check(kbc::fade_of(1300, 0, 1000, 0.2f, 0.2f) == 0.f && kbc::fade_of(1001, 0, 1000, 0.2f, 0) == 0.f, "out");
    check(near(kbc::fade_of(200, 0, 100, 0.2f, 0.2f), 0.25f), "ended half way in: half of half");
    check(kbc::fade_of(50, 0, 1000, 0.1f, 0.2f) == 0.5f, "an end still to come changes nothing");

    const float half = 0.70710678f;
    float turn[4] = {0, 0, 0, 1}, place[4] = {1, 1, 1, 7}, size[4] = {1, 1, 1, 7};
    kbc::Value v;
    v.turn = {0, 0, half, half};  // 90 degrees about z
    v.place = {3, 3, 3};
    v.size = {3, 3, 3};
    v.channels = kbc::kTurn | kbc::kPlace | kbc::kSize;
    kbc::blend(turn, place, size, v, 0);
    check(turn[3] == 1 && place[0] == 1 && size[0] == 1, "weight 0 touches nothing");
    kbc::blend(turn, place, size, v, 0.5f);
    check(near(degrees_of({turn[0], turn[1], turn[2], turn[3]}), 45, 0.01f) && place[0] == 2 && size[1] == 2, "half");
    check(place[3] == 7 && size[3] == 7, "the fourth lane stays");

    // added in the bone's own frame: a bone turned 90 about x, then 90 about its own z
    float t2[4] = {half, 0, 0, half}, p2[3] = {1, 2, 3}, s2[3] = {2, 2, 2};
    kbc::Value add = v;
    add.place = {1, 0, 0};
    add.size = {0.5f, 1, 1};
    kbc::turn_by_code(t2, p2, s2, add, false, 1);
    const kbc::Quat want = kbc::mul({half, 0, 0, half}, {0, 0, half, half});
    check(near(t2[0], want.x) && near(t2[1], want.y) && near(t2[2], want.z) && near(t2[3], want.w), "added after, in its own frame");
    check(near(want.y, -0.5f), "not before");
    check(p2[0] == 2 && p2[1] == 2 && s2[0] == 1 && s2[1] == 2, "offset added, scale multiplied");
    kbc::turn_by_code(t2, p2, s2, v, true, 1);
    check(near(t2[2], half) && near(t2[0], 0) && p2[0] == 3 && s2[0] == 3, "replaced");
    float t3[4] = {0, 0, 0, 1}, p3[3] = {0, 0, 0}, s3[3] = {1, 1, 1};
    kbc::turn_by_code(t3, p3, s3, add, false, 0.5f);
    check(near(degrees_of({t3[0], t3[1], t3[2], t3[3]}), 45, 0.01f) && p3[0] == 0.5f && s3[0] == 0.75f, "added by half");

    // the short way round: q and -q are one turn
    const kbc::Quat n = kbc::nlerp({0, 0, 0, 1}, {0, 0, -half, -half}, 0.5f);
    check(near(std::fabs(degrees_of(n)), 45, 0.01f), "short way");
}

}  // namespace

int main() {
    reads_what_it_says();
    refuses();
    time_and_frames();
    weights();
    if (g_fail) {
        std::fprintf(stderr, "bone_clip_test: %d failure(s)\n", g_fail);
        return 1;
    }
    std::puts("bone_clip_test: PASS");
    return 0;
}
