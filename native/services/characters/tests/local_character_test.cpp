// SPDX-License-Identifier: MIT
// The local character read (local_character_core.h) on a fake memory laid out as clients 27234833 and 27410447 lay out the
// pregame and its save system: the selection, both storages, no selection, an empty slot, a bad slot id, unreadable memory,
// a name too long or with a NUL, and a name cut between UTF-8 characters.
#include "../local_character_core.h"

#include <cstdio>
#include <string>
#include <vector>

static int g_fail = 0, g_checks = 0;
#define CHECK(cond)                                                     \
    do {                                                                \
        ++g_checks;                                                     \
        if (!(cond)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++g_fail;                                                   \
        }                                                               \
    } while (0)

int main() {
    using namespace local_characters;
    const Layout layout{320, 459342, 459344, 10968, 22016, 1376, 16, 304};
    CHECK(layout.complete());
    CHECK(!Layout{}.complete());

    std::vector<uint8_t> memory(1024 + 459345 + 16 + 2 * 8192);  // the pregame, the save system, both storages' names
    const uintptr_t base = 0x100000;  // where the fake memory is said to be
    const uintptr_t pregame = base, save = base + 1024, names = base + 1024 + 459345 + 16;
    const auto at = [&](uintptr_t address) { return memory.data() + (address - base); };
    const auto put = [&](uintptr_t address, const void* from, size_t n) { std::memcpy(at(address), from, n); };
    bool fail_reads = false;
    const auto read = [&](void* to, uintptr_t from, size_t n) {
        if (fail_reads || from < base || from + n > base + memory.size()) return false;
        std::memcpy(to, at(from), n);
        return true;
    };
    const auto select = [&](uint16_t slot_id, uint8_t valid) {
        put(save + layout.selected, &slot_id, 2);
        put(save + layout.selected_valid, &valid, 1);
    };
    const auto character = [&](uint32_t storage, uint32_t index, uint8_t first_id_byte, const std::string& name) {
        const uintptr_t record = save + layout.records + storage * layout.stride + (index - 1) * layout.record_size;
        uint8_t id[16] = {};
        for (int i = 0; i < 16; ++i) id[i] = first_id_byte ? static_cast<uint8_t>(first_id_byte + i) : 0;
        put(record + layout.guid, id, 16);
        const uintptr_t text = names + storage * 8192 + index * 300;
        put(text, name.data(), name.size());
        const uint64_t pointer = text, len = name.size();
        put(record + layout.name, &pointer, 8);
        put(record + layout.name + 8, &len, 8);
    };
    const uint64_t save_address = save;
    put(pregame + layout.save2, &save_address, 8);
    character(0, 3, 0x10, "Aelin");
    character(1, 16, 0x40, "Br\xc3\xa9n");

    Pick p;
    select(3, 0);
    CHECK(!read_selection(layout, pregame, read, &p));  // nothing selected
    select(3, 1);
    CHECK(read_selection(layout, pregame, read, &p));
    CHECK(p.slot == 3 && p.steam == 0 && p.id[0] == 0x10 && p.id[15] == 0x1f);
    CHECK(std::string(p.name, p.name_len) == "Aelin");

    select(static_cast<uint16_t>(1 << 8 | 16), 1);  // Steam Cloud, the last slot
    CHECK(read_selection(layout, pregame, read, &p));
    CHECK(p.slot == 16 && p.steam == 1 && p.id[0] == 0x40 && std::string(p.name, p.name_len) == "Br\xc3\xa9n");

    // a bad slot id, an empty slot (no id), memory that cannot be read, a null save system
    for (const uint16_t bad : {uint16_t{0}, uint16_t{17}, uint16_t{2 << 8 | 1}}) {
        select(bad, 1);
        CHECK(!read_selection(layout, pregame, read, &p));
    }
    select(4, 1);  // never written
    CHECK(!read_selection(layout, pregame, read, &p));
    select(3, 1);
    fail_reads = true;
    CHECK(!read_selection(layout, pregame, read, &p));
    fail_reads = false;
    CHECK(!read_selection(layout, 0, read, &p));
    const uint64_t none = 0;
    put(pregame + layout.save2, &none, 8);
    CHECK(!read_selection(layout, pregame, read, &p));
    put(pregame + layout.save2, &save_address, 8);

    // a name that is no name leaves the id; a long one is cut between characters
    character(0, 3, 0x10, std::string(257, 'a'));
    CHECK(read_selection(layout, pregame, read, &p) && p.name_len == 0 && p.id[0] == 0x10);
    character(0, 3, 0x10, std::string("a\0b", 3));
    CHECK(read_selection(layout, pregame, read, &p) && p.name_len == 0);
    std::string accents;
    for (int i = 0; i < 100; ++i) accents += "\xc3\xa9";  // 200 bytes; byte 124 is inside no character, byte 123 is
    character(0, 3, 0x10, "x" + accents);
    CHECK(read_selection(layout, pregame, read, &p) && p.name_len == 123);
    CHECK((static_cast<unsigned char>(p.name[p.name_len - 1]) & 0xC0) == 0x80);  // ends with a whole character

    std::printf("local_character_test: %d checks, %d failed\n", g_checks, g_fail);
    return g_fail ? 1 : 0;
}
