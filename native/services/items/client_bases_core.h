// SPDX-License-Identifier: MIT
// The bases a game client knows (sigdb feature bases.client). Portable: the caller gives the guarded read, so the host
// test runs it over fake memory (tests/client_bases_test.cpp).
//
// The layout is GreeneyeDS's Find's and Quick Deposit's (MIT, Copyright (c) 2026 Greeneye0): the client's input object
// keeps the permissions, the player's position and a pointer to the base registry, which points back at those
// permissions; the registry holds a count and the records in line, each with its chests' ids and its box.
#ifndef KILN_CLIENT_BASES_CORE_H
#define KILN_CLIENT_BASES_CORE_H
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <vector>

namespace client_bases {

struct Layout {
    int64_t registry = 0, permissions = 0, player_pos = 0;  // on the input object
    int64_t registry_permissions = -1, count = -1, records = -1;
    int64_t stride = 0, chests = -1, chest_count = -1, min = -1, max = -1;  // of one record
    bool complete() const {
        const auto in = [this](int64_t at, int64_t size) { return at >= 0 && at + size <= stride; };
        return registry > 0 && permissions > 0 && player_pos > 0 && registry_permissions >= 0 && count >= 0 &&
               records >= 0 && stride > 0 && stride <= 0x10000 && in(chests, 8) && in(chest_count, 8) && in(min, 12) &&
               in(max, 12);
    }
};

inline constexpr uint32_t kMaxBases = 1024, kMaxChests = 4096;

struct Base {
    float min[3] = {}, max[3] = {};
    uintptr_t chest_ids = 0;
    uint32_t chest_count = 0;
    bool standing = false;
    bool boxed = false;  // it has a box; a record without one (inside out, not finite) is no base
};

enum class Found : uint8_t {
    Ok,
    None,  // no input object or no registry yet: unknown, and nothing is wrong
    Bad,   // the memory is not what the layout says (or cannot be read): unknown, worth a line in the log
};

// The registry of the client whose input object is `input`, how many bases it holds and where the player is (world
// metres). `read(void* to, uintptr_t from, size_t n)` is the guarded read.
template <class Read>
Found open(const Layout& l, uintptr_t input, Read read, uintptr_t* registry, uint32_t* count, float pos[3]) {
    *registry = 0, *count = 0;
    if (!input) return Found::None;
    uintptr_t back = 0;
    int64_t fixed[3] = {};
    if (!read(registry, input + static_cast<uintptr_t>(l.registry), sizeof *registry)) return Found::Bad;
    if (!*registry) return Found::None;
    if (!read(&back, *registry + static_cast<uintptr_t>(l.registry_permissions), sizeof back) ||
        back != input + static_cast<uintptr_t>(l.permissions) ||
        !read(fixed, input + static_cast<uintptr_t>(l.player_pos), sizeof fixed) ||
        !read(count, *registry + static_cast<uintptr_t>(l.count), sizeof *count) || *count > kMaxBases)
        return *count = 0, Found::Bad;
    for (int i = 0; i < 3; ++i) pos[i] = static_cast<float>(static_cast<double>(fixed[i]) / 4294967296.0);
    return Found::Ok;
}

// Record `index` of an open registry.
template <class Read>
Found record(const Layout& l, uintptr_t registry, uint32_t index, const float pos[3], Read read, Base* b) {
    const uintptr_t at = registry + static_cast<uintptr_t>(l.records) + static_cast<uintptr_t>(l.stride) * index;
    uint64_t chests = 0;
    if (!read(b->min, at + static_cast<uintptr_t>(l.min), sizeof b->min) ||
        !read(b->max, at + static_cast<uintptr_t>(l.max), sizeof b->max) ||
        !read(&b->chest_ids, at + static_cast<uintptr_t>(l.chests), sizeof b->chest_ids) ||
        !read(&chests, at + static_cast<uintptr_t>(l.chest_count), sizeof chests) || chests > kMaxChests)
        return Found::Bad;
    b->standing = b->boxed = true;
    for (int a = 0; a < 3; ++a) {
        b->boxed = b->boxed && std::isfinite(b->min[a]) && std::isfinite(b->max[a]) && b->min[a] <= b->max[a];
        b->standing = b->standing && pos[a] >= b->min[a] && pos[a] < b->max[a];
    }
    b->standing = b->standing && b->boxed;
    b->chest_count = b->chest_ids ? static_cast<uint32_t>(chests) : 0;
    return Found::Ok;
}

// Every base. A record without a box is left out: nobody can stand in it, and it must not hide the others. Only Found::Ok
// leaves a list in *out (empty: the client knows no base).
template <class Read>
Found collect(const Layout& l, uintptr_t input, Read read, std::vector<Base>* out) {
    out->clear();
    uintptr_t registry = 0;
    uint32_t count = 0;
    float pos[3] = {};
    if (const Found f = open(l, input, read, &registry, &count, pos); f != Found::Ok) return f;
    for (uint32_t i = 0; i < count; ++i) {
        Base b;
        if (const Found f = record(l, registry, i, pos, read, &b); f != Found::Ok) return out->clear(), f;
        if (b.boxed) out->push_back(b);
    }
    // records, and not one with a box: the layout has moved, so this is not "no base"
    return count && out->empty() ? Found::Bad : Found::Ok;
}

// The ids of one base's chests, empty slots left out. false: the list cannot be read (unknown).
template <class Read>
bool chests(const Base& base, Read read, std::vector<uint32_t>* out) {
    out->clear();
    for (uint32_t i = 0; i < base.chest_count; ++i) {
        uint32_t id = 0;
        if (!read(&id, base.chest_ids + sizeof id * i, sizeof id)) return out->clear(), false;
        if (id) out->push_back(id);
    }
    return true;
}

}  // namespace client_bases
#endif
