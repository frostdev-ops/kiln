// SPDX-License-Identifier: MIT
// Host tests only (wind_test.cpp, wind_service_test.cpp): a stand-in for the server's WeatherSystem.
#pragma once
#include <vector>

#include "wind_core.h"

namespace kiln::wind::test {

inline constexpr int64_t kSecond = 1'000'000'000;
inline constexpr float kPi = 3.14159265358979f;

// A WeatherSystem of one cloud layer with a two-page handle table, and a resource with two phenomena.
struct Fake {
    Layout l;
    std::vector<uint8_t> ws = std::vector<uint8_t>(0x100, 0), layers = std::vector<uint8_t>(0x18, 0),
                         pages = std::vector<uint8_t>(2 * 64, 0), res = std::vector<uint8_t>(0x800, 0);
    std::vector<uint8_t> entries[2];
    explicit Fake(int64_t stride = 72) {
        l.mode = 8; l.layers = 0xc8; l.layer_count = 0xd0; l.layer_stride = 0x18; l.layer_cur = 0x10; l.layer_prev = 0x14;
        l.inst_shift = 0x50; l.inst_mask = 0x60; l.inst_page_count = 0x30; l.inst_pages = 0x28; l.inst_stride = stride;
        l.phenomenon = 1; l.rotation = 0x20; l.speed = 0x28; l.spawned = 0x30; l.despawn = 0x38;
        l.res_phenomena = 0x6c; l.phenomenon_stride = 0xb0; l.spawn_fade = 0x58; l.despawn_fade = 0x60;
        put(ws, l.layers, layers.data());
        put<uint64_t>(ws, l.layer_count, 1);
        ws[l.inst_shift] = 2;  // four entries a page
        put<uint64_t>(ws, l.inst_mask, 3);
        put<uint64_t>(ws, l.inst_page_count, 2);
        put(ws, l.inst_pages, pages.data());
        for (int p = 0; p < 2; ++p) {
            entries[p].assign(static_cast<size_t>(4 * stride), 0);
            put(pages, p * 64 + 8, entries[p].data());
            put<uint64_t>(pages, p * 64 + 0x10, 4);
        }
        put<int32_t>(res, l.res_phenomena, 0x100);
        put<uint32_t>(res, l.res_phenomena + 4, 2);
        for (int i = 0; i < 2; ++i) {
            const size_t rec = l.res_phenomena + 0x100 + i * 0xb0;
            put<int64_t>(res, rec + l.spawn_fade, (i ? 30 : 20) * kSecond);
            put<int64_t>(res, rec + l.despawn_fade, (i ? 30 : 20) * kSecond);
        }
    }
    template <typename T>
    static void put(std::vector<uint8_t>& b, size_t at, T v) { std::memcpy(&b[at], &v, sizeof v); }
    // an instance in `slot` with generation `gen`; the handle that names it
    uint32_t add(uint32_t slot, uint32_t gen, uint8_t layer, uint8_t phen, float rotation, float speed, int64_t spawned,
                 int64_t despawn) {
        std::vector<uint8_t>& page = entries[slot >> 2];
        const size_t e = (slot & 3) * static_cast<size_t>(l.inst_stride);
        put<uint32_t>(page, e, gen | 0x80000000u);  // the game sets the top bit on a live entry
        const size_t i = e + 8;
        page[i] = layer;
        page[i + 1] = phen;
        put(page, i + 0x20, rotation);
        put(page, i + 0x28, speed);
        put(page, i + 0x30, spawned);
        put(page, i + 0x38, despawn);
        return gen << 16 | slot;
    }
    void running(uint32_t current, uint32_t previous) {
        put(layers, l.layer_cur, current);
        put(layers, l.layer_prev, previous);
    }
    Drift drift(int64_t now, bool resource = true) const {
        return read_drift(ws.data(), resource ? res.data() : nullptr, l, now);
    }
};

}  // namespace kiln::wind::test
