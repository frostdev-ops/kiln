// SPDX-License-Identifier: MIT
// gate: binder visuals (bone clips' game-free part: the reader of the .kbclip files mods bring, and how a sampled clip or a turn by
// code is laid over a bone; tests/bone_clip_test.cpp)
// Shared by own_pose.cpp (bones of a mod's own) and bone_layer.cpp (the player's bones). The files come from mods: parse() checks
// every field and every value before any of it is used and keeps its own copy, so sample() can't read outside it, allocates nothing
// and can run on any thread.
//
// KBC1, little-endian:
//   char[4] "KBC1"; u16 version (1); u16 fps; u16 frames; u16 tracks; u16 keeps; u16 flags (1 loops, 2 moves player bones,
//   4 moves own bones); f32 seconds; u8 set_skeleton[16] (all 0: no bone set)                                        36 bytes
//   tracks x { u16 joint; u8 channels (1 turn, 2 place, 4 size); u8 0; f32 weight (0 to 1); u32 offset }             12 bytes each
//   keeps x u16 joint: the player's bones that keep the direction the game gave them
//   padding to 4
//   per track, at `offset` bytes from the start of the file: the channels it has, one after another, each with every frame:
//   turn i16[4] (x, y, z, w) / 32767, then place f32[3], then size f32[3]
// Joint numbers are those of the set's skeleton (0 to 101 are the player's). Frame i is at i / fps seconds. A looping clip whose
// `seconds` reach past its last frame is blended from there back to the first; one that ends on a copy of its first frame has
// `seconds` = (frames - 1) / fps and wraps there.
#pragma once
#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <string>
#include <vector>

namespace kbc {

// kiln-game-value: kept: the player character's 102 joints (hierarchy 87b29df6), which every bone set and clip file is made
// for; nothing is sent to the game when its graph gives another count (own_pose_core.h, the bones-native lane 12-25)
constexpr uint32_t kGameJoints = 102;
// kiln-game-value: not a game value: joint numbers go into a u8 in chains and colliders, so a set's skeleton has at most 255 joints
constexpr uint32_t kMaxJoints = 255;
// kiln-game-value: not a game value: the .kbclip format's own sizes
constexpr size_t kHeaderBytes = 36, kTrackBytes = 12;
// kiln-game-value: not a game value: Kiln reads no clip file over 32 MiB
constexpr size_t kMaxBytes = size_t{32} << 20;

enum : uint8_t { kTurn = 1, kPlace = 2, kSize = 4, kReplaces = 8 };
enum : uint16_t { kLoops = 1, kMovesPlayerBones = 2, kMovesOwnBones = 4 };

struct Quat {
    float x = 0, y = 0, z = 0, w = 1;
};
struct Vec3 {
    float x = 0, y = 0, z = 0;
};

inline float unit_range(float v) { return v > 0 ? (v < 1 ? v : 1) : 0; }  // NaN: 0

inline Quat normalized(const Quat& q) {
    const float n = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
    if (!(n > 1e-12f) || !std::isfinite(n)) return Quat{};
    const float s = 1.f / std::sqrt(n);
    return {q.x * s, q.y * s, q.z * s, q.w * s};
}

// a then b in a's own frame: the Hamilton product a * b.
inline Quat mul(const Quat& a, const Quat& b) {
    return {a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y, a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
            a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w, a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z};
}

// From a towards b by t (0 to 1) the short way round.
inline Quat nlerp(const Quat& a, const Quat& b, float t) {
    const float sign = a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w < 0 ? -1.f : 1.f;
    return normalized({a.x + (b.x * sign - a.x) * t, a.y + (b.y * sign - a.y) * t, a.z + (b.z * sign - a.z) * t,
                       a.w + (b.w * sign - a.w) * t});
}

inline Vec3 lerp(const Vec3& a, const Vec3& b, float t) { return {a.x + (b.x - a.x) * t, a.y + (b.y - a.y) * t, a.z + (b.z - a.z) * t}; }

struct Track {
    uint16_t joint = 0;
    uint8_t channels = 0;
    float weight = 1;
    uint32_t offset = 0;
};

// The two frames round a moment and how far it is from `a` to `b`.
struct Frame {
    uint32_t a = 0, b = 0;
    float t = 0;
};

// One bone of a clip at one moment. Only the channels named are set.
struct Value {
    Quat turn;
    Vec3 place;
    Vec3 size{1, 1, 1};
    uint8_t channels = 0;
};

class Clip {
public:
    std::string name;  // "mod:clip" from the managed side, for the log; no reader sets it
    uint16_t fps = 0, frames = 0, flags = 0;
    float seconds = 0;
    uint8_t set_skeleton[16] = {};
    std::vector<Track> tracks;
    std::vector<uint16_t> keeps;

    bool loops() const { return flags & kLoops; }
    bool has_set() const {
        static const uint8_t none[16] = {};
        return std::memcmp(set_skeleton, none, 16) != 0;
    }
    // The clip's length: what the file says, and its frames' where it says nothing.
    float length() const { return seconds > 0 ? seconds : (frames > 1 ? static_cast<float>(frames - 1) / fps : 0.f); }

    // False with a reason: the file is refused whole and `out` is left as it was.
    static bool parse(const uint8_t* data, size_t size, Clip& out, const char** why) {
        auto refuse = [&](const char* reason) {
            if (why) *why = reason;
            return false;
        };
        if (!data || size < kHeaderBytes) return refuse("the file is shorter than a clip's header");
        if (size > kMaxBytes) return refuse("the file is larger than 32 MiB");
        if (std::memcmp(data, "KBC1", 4) != 0) return refuse("it isn't a bone clip (no KBC1 at the start)");
        // kiln-game-value: not a game value: .kbclip's own
        if (u16(data + 4) != 1) return refuse("it is a clip of another version than 1");
        Clip c;
        c.fps = u16(data + 6);  // kiln-game-value: not a game value: .kbclip's own
        c.frames = u16(data + 8);  // kiln-game-value: not a game value: .kbclip's own
        const uint32_t tracks = u16(data + 10), keeps = u16(data + 12);  // kiln-game-value: not a game value: .kbclip's own
        c.flags = u16(data + 14);  // kiln-game-value: not a game value: .kbclip's own
        c.seconds = f32(data + 16);  // kiln-game-value: not a game value: .kbclip's own
        std::memcpy(c.set_skeleton, data + 20, 16);
        if (c.fps < 1 || c.fps > 240) return refuse("its frame rate isn't 1 to 240");
        if (c.frames < 1) return refuse("it has no frame");
        if (tracks > kMaxJoints || keeps > kGameJoints) return refuse("it names more bones than there are");
        if (c.flags & ~(kLoops | kMovesPlayerBones | kMovesOwnBones)) return refuse("it has flags this Kiln doesn't know");
        if (!std::isfinite(c.seconds) || c.seconds < 0 || c.seconds > 3600) return refuse("its length isn't 0 to 3600 seconds");
        const uint64_t tables = kHeaderBytes + uint64_t{tracks} * kTrackBytes + uint64_t{keeps} * 2;
        if (tables > size) return refuse("its tables reach past the end of the file");

        bool seen[kMaxJoints] = {};
        c.tracks.reserve(tracks);
        for (uint32_t i = 0; i < tracks; ++i) {
            const uint8_t* p = data + kHeaderBytes + i * kTrackBytes;
            Track t{u16(p), p[2], f32(p + 4), u32(p + 8)};  // kiln-game-value: not a game value: .kbclip's own
            if (t.joint >= (c.has_set() ? kMaxJoints : kGameJoints)) return refuse("a track's bone isn't in the skeleton");
            if (seen[t.joint]) return refuse("two tracks move one bone");
            seen[t.joint] = true;
            if (!t.channels || (t.channels & ~(kTurn | kPlace | kSize)) || p[3]) return refuse("a track's channels aren't known");
            if (!(t.weight >= 0 && t.weight <= 1)) return refuse("a track's weight isn't 0 to 1");
            const uint64_t bytes = uint64_t{c.frames} * ((t.channels & kTurn ? 8 : 0) + (t.channels & kPlace ? 12 : 0) +
                                                         (t.channels & kSize ? 12 : 0));
            if (t.offset < tables || t.offset > size || bytes > size - t.offset) return refuse("a track's frames lie outside the file");
            c.tracks.push_back(t);
        }
        c.keeps.reserve(keeps);
        for (uint32_t i = 0; i < keeps; ++i) {
            const uint16_t j = u16(data + kHeaderBytes + tracks * kTrackBytes + i * 2);
            if (j >= kGameJoints) return refuse("a bone that keeps its direction isn't one of the player's");
            c.keeps.push_back(j);
        }
        c.bytes_.assign(data, data + size);
        for (const Track& t : c.tracks) {
            const uint8_t* p = c.bytes_.data() + t.offset;
            if (t.channels & kTurn)
                for (uint32_t f = 0; f < c.frames; ++f, p += 8) {
                    const float x = i16(p), y = i16(p + 2), z = i16(p + 4), w = i16(p + 6);
                    // a unit quaternion as written is 32767 long; under half of that no direction is left to read
                    if (x * x + y * y + z * z + w * w < 16384.f * 16384.f) return refuse("a turn in it has no direction");
                }
            const uint32_t vectors = (t.channels & kPlace ? 1 : 0) + (t.channels & kSize ? 1 : 0);
            for (uint32_t f = 0; f < vectors * c.frames * 3; ++f, p += 4)
                // metres or factors of a bone: nothing on a body is a thousand of either
                if (!(std::fabs(f32(p)) <= 1000.f)) return refuse("a place or size in it isn't a usable number");
        }
        out = std::move(c);
        return true;
    }

    // The frames round `time` seconds into the clip.
    Frame at(double time) const {
        const uint32_t last = frames - 1u;
        if (!last || !std::isfinite(time)) return {};
        double pos = time * fps;
        double end = last;
        if (loops()) {
            end = static_cast<double>(length()) * fps;
            if (!(end > last + 0.01)) end = last;  // `seconds` is a float: (frames - 1) / fps comes back a hair off
            pos = std::fmod(pos, end);
            if (pos < 0) pos += end;
            if (pos >= last) return end > last ? Frame{last, 0, unit_range(static_cast<float>((pos - last) / (end - last)))} : Frame{};
        } else {
            pos = std::clamp(pos, 0.0, end);
            if (pos >= last) return {last, last, 0};
        }
        const uint32_t a = static_cast<uint32_t>(pos);
        return {a, a + 1, static_cast<float>(pos - a)};
    }

    // A clip held at a place, 0 (its first frame) to 1 (its last).
    Frame held(float place) const {
        const uint32_t last = frames - 1u;
        const float pos = unit_range(place) * last;
        const uint32_t a = static_cast<uint32_t>(pos);
        return a >= last ? Frame{last, last, 0} : Frame{a, a + 1, pos - a};
    }

    // What one of this clip's own tracks says at a moment. `f` is from at() or held() of this clip.
    Value sample(const Track& t, const Frame& f) const {
        Value v;
        v.channels = t.channels;
        const uint8_t* p = bytes_.data() + t.offset;
        const uint32_t a = std::min<uint32_t>(f.a, frames - 1u), b = std::min<uint32_t>(f.b, frames - 1u);
        if (t.channels & kTurn) {
            v.turn = nlerp(turn_at(p, a), turn_at(p, b), f.t);
            p += size_t{8} * frames;
        }
        if (t.channels & kPlace) {
            v.place = lerp(vec_at(p, a), vec_at(p, b), f.t);
            p += size_t{12} * frames;
        }
        if (t.channels & kSize) v.size = lerp(vec_at(p, a), vec_at(p, b), f.t);
        return v;
    }

private:
    std::vector<uint8_t> bytes_;

    static uint16_t u16(const uint8_t* p) { return static_cast<uint16_t>(p[0] | p[1] << 8); }
    // kiln-game-value: not a game value: little-endian bytes
    static uint32_t u32(const uint8_t* p) { return u16(p) | static_cast<uint32_t>(u16(p + 2)) << 16; }
    static float i16(const uint8_t* p) { return static_cast<float>(static_cast<int16_t>(u16(p))); }
    static float f32(const uint8_t* p) {
        const uint32_t v = u32(p);
        float f;
        std::memcpy(&f, &v, 4);
        return f;
    }
    static Quat turn_at(const uint8_t* p, uint32_t frame) {
        p += size_t{8} * frame;
        return normalized({i16(p) / 32767.f, i16(p + 2) / 32767.f, i16(p + 4) / 32767.f, i16(p + 6) / 32767.f});
    }
    static Vec3 vec_at(const uint8_t* p, uint32_t frame) {
        p += size_t{12} * frame;
        return {f32(p), f32(p + 4), f32(p + 8)};  // kiln-game-value: not a game value: little-endian bytes
    }
};

// Milliseconds from one time to another, for any two 64-bit numbers.
inline double ms_between(int64_t from, int64_t to) { return static_cast<double>(to) - static_cast<double>(from); }

// The moment of a row that plays or is held: `place` NaN = it runs, from `start_ms` at `speed`.
inline Frame frame_of(const Clip& c, int64_t now_ms, int64_t start_ms, float speed, float place) {
    if (!std::isnan(place)) return c.held(place);
    return c.at(ms_between(start_ms, now_ms) * speed / 1000.0);
}

// How much of a row's weight shows now: in over `fade_in` seconds from its start, out over `fade_out` from `end_ms` (0: it plays).
inline float fade_of(int64_t now_ms, int64_t start_ms, int64_t end_ms, float fade_in, float fade_out) {
    const double played = ms_between(start_ms, end_ms && end_ms < now_ms ? end_ms : now_ms);
    const float in = fade_in > 0 ? unit_range(static_cast<float>(played / 1000.0 / fade_in)) : 1.f;
    if (!end_ms || now_ms < end_ms) return in;
    return fade_out > 0 ? in * (1.f - unit_range(static_cast<float>(ms_between(end_ms, now_ms) / 1000.0 / fade_out))) : 0.f;
}

// A bone as the game lays it out: turn (x, y, z, w), place and size. Both the player's pose frame and the finished joints have
// these as 16-byte elements; the helpers below only touch what they name.

// Lays a clip's bone over it by `weight` (0 to 1).
inline void blend(float* turn, float* place, float* size, const Value& v, float weight) {
    const float w = unit_range(weight);
    if (w <= 0) return;
    if (v.channels & kTurn) {
        const Quat q = nlerp({turn[0], turn[1], turn[2], turn[3]}, v.turn, w);
        turn[0] = q.x, turn[1] = q.y, turn[2] = q.z, turn[3] = q.w;
    }
    if (v.channels & kPlace) {
        const Vec3 p = lerp({place[0], place[1], place[2]}, v.place, w);
        place[0] = p.x, place[1] = p.y, place[2] = p.z;
    }
    if (v.channels & kSize) {
        const Vec3 s = lerp({size[0], size[1], size[2]}, v.size, w);
        size[0] = s.x, size[1] = s.y, size[2] = s.z;
    }
}

// A turn mods' code asks for: added to the bone (the turn in the bone's own frame, the offset to its place, the scale times its
// size), or with kReplaces in its stead. `v.channels` says which of the three it has.
inline void turn_by_code(float* turn, float* place, float* size, const Value& v, bool replaces, float weight) {
    if (replaces) return blend(turn, place, size, v, weight);
    const float w = unit_range(weight);
    if (w <= 0) return;
    if (v.channels & kTurn) {
        const Quat q = normalized(mul({turn[0], turn[1], turn[2], turn[3]}, nlerp(Quat{}, v.turn, w)));
        turn[0] = q.x, turn[1] = q.y, turn[2] = q.z, turn[3] = q.w;
    }
    if (v.channels & kPlace) place[0] += v.place.x * w, place[1] += v.place.y * w, place[2] += v.place.z * w;
    if (v.channels & kSize) size[0] *= 1 + (v.size.x - 1) * w, size[1] *= 1 + (v.size.y - 1) * w, size[2] *= 1 + (v.size.z - 1) * w;
}

}  // namespace kbc
