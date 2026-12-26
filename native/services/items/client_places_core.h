// SPDX-License-Identifier: MIT
// The graves and flame altars a game client's map knows (sigdb feature places.client). Portable: the caller gives the
// guarded read, so the host test runs it over fake memory (tests/client_places_test.cpp).
//
// Both lists are in the client world's G38UiPlayData: the graves {data, count}, one slot each, and the altar list
// {records, count}, each record with its own altars. Where they are and what a slot holds is GreeneyeDS's Embervale
// Teleport's and Town Portals' (MIT, Copyright (c) 2026 Greeneye0).
#ifndef KILN_CLIENT_PLACES_CORE_H
#define KILN_CLIENT_PLACES_CORE_H
#include <cstddef>
#include <cstdint>
#include <vector>

namespace client_places {

struct Layout {
    int64_t graves = 0, altars = 0;  // on G38UiPlayData
    int64_t grave_stride = 0, grave_position = -1;
    int64_t base_stride = 0, base_altars = -1, base_altar_count = -1;
    int64_t altar_stride = 0, altar_entity = -1, altar_position = -1, altar_preferred = -1;
    bool complete() const {
        const auto in = [](int64_t at, int64_t size, int64_t stride) { return stride > 0 && stride <= 0x10000 && at >= 0 && at + size <= stride; };
        return graves > 0 && altars > 0 && in(grave_position, 24, grave_stride) && in(base_altars, 8, base_stride) &&
               in(base_altar_count, 8, base_stride) && in(altar_entity, 4, altar_stride) &&
               in(altar_position, 24, altar_stride) && in(altar_preferred, 1, altar_stride);
    }
};

inline constexpr uint64_t kMaxGraves = 64, kMaxBaseRecords = 64, kMaxAltarsOfBase = 256;

struct Place {
    uint32_t entity = 0;
    bool preferred = false;
    double x = 0, y = 0, z = 0;  // metres
};

enum class Found : uint8_t {
    Ok,
    None,  // no G38UiPlayData: unknown, and nothing is wrong
    Bad,   // the memory is not what the layout says (or cannot be read): unknown, worth a line in the log
};

enum class Slot : uint8_t { Place, Empty, Nonsense };

// Three 32.32 fixed-point values. All zero is a slot not in use; a place lies inside the world's bounds.
template <class Read>
bool position(uintptr_t at, Read read, Place* p, Slot* slot) {
    int64_t fixed[3] = {};
    if (!read(fixed, at, sizeof fixed)) return false;
    constexpr int64_t kBound = 100000LL * 4294967296LL;
    if (!fixed[0] && !fixed[1] && !fixed[2])
        *slot = Slot::Empty;
    else if (fixed[1] <= 0 || fixed[1] > kBound || fixed[0] < 0 || fixed[2] < 0 || fixed[0] > kBound || fixed[2] > kBound)
        *slot = Slot::Nonsense;
    else
        *slot = Slot::Place;
    p->x = static_cast<double>(fixed[0]) / 4294967296.0;
    p->y = static_cast<double>(fixed[1]) / 4294967296.0;
    p->z = static_cast<double>(fixed[2]) / 4294967296.0;
    return true;
}

// {pointer, u64 count} at `at`, the count at most `most`.
template <class Read>
bool list(uintptr_t at, uint64_t most, Read read, uintptr_t* data, uint64_t* count) {
    return read(data, at, sizeof *data) && read(count, at + sizeof(uint64_t), sizeof *count) && *count <= most &&
           (*data || !*count);
}

// Every grave. Only Found::Ok leaves a list in *out (empty: the map has no grave).
template <class Read>
Found graves(const Layout& l, uintptr_t ui, Read read, std::vector<Place>* out) {
    out->clear();
    if (!ui) return Found::None;
    uintptr_t data = 0;
    uint64_t count = 0;
    if (!list(ui + static_cast<uintptr_t>(l.graves), kMaxGraves, read, &data, &count)) return Found::Bad;
    bool nonsense = false;
    for (uint64_t i = 0; i < count; ++i) {
        Place p;
        Slot slot = Slot::Empty;
        if (!position(data + static_cast<uintptr_t>(l.grave_stride) * i + static_cast<uintptr_t>(l.grave_position), read, &p, &slot))
            return out->clear(), Found::Bad;
        if (slot == Slot::Place) out->push_back(p);
        nonsense = nonsense || slot == Slot::Nonsense;
    }
    // slots, and not one reads as a place: the layout has moved, so this is not "no grave"
    return nonsense && out->empty() ? Found::Bad : Found::Ok;
}

// Every altar of every record. Results as graves().
template <class Read>
Found altars(const Layout& l, uintptr_t ui, Read read, std::vector<Place>* out) {
    out->clear();
    if (!ui) return Found::None;
    uintptr_t records = 0;
    uint64_t count = 0;
    if (!list(ui + static_cast<uintptr_t>(l.altars), kMaxBaseRecords, read, &records, &count)) return Found::Bad;
    bool nonsense = false;
    for (uint64_t r = 0; r < count; ++r) {
        const uintptr_t record = records + static_cast<uintptr_t>(l.base_stride) * r;
        uintptr_t data = 0;
        uint64_t n = 0;
        if (!read(&data, record + static_cast<uintptr_t>(l.base_altars), sizeof data) ||
            !read(&n, record + static_cast<uintptr_t>(l.base_altar_count), sizeof n) || n > kMaxAltarsOfBase || (!data && n))
            return out->clear(), Found::Bad;
        for (uint64_t i = 0; i < n; ++i) {
            const uintptr_t at = data + static_cast<uintptr_t>(l.altar_stride) * i;
            Place p;
            Slot slot = Slot::Empty;
            uint8_t preferred = 0;
            if (!position(at + static_cast<uintptr_t>(l.altar_position), read, &p, &slot) ||
                !read(&p.entity, at + static_cast<uintptr_t>(l.altar_entity), sizeof p.entity) ||
                !read(&preferred, at + static_cast<uintptr_t>(l.altar_preferred), sizeof preferred))
                return out->clear(), Found::Bad;
            p.preferred = preferred == 1;
            if (slot == Slot::Place) out->push_back(p);
            nonsense = nonsense || slot == Slot::Nonsense || preferred > 1;
        }
    }
    return nonsense && out->empty() ? Found::Bad : Found::Ok;
}

}  // namespace client_places
#endif
