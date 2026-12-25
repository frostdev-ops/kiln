// SPDX-License-Identifier: MIT
// The players a game client knows of (client_players_core.h) on a fake memory laid out as clients 27234833 and 27410447 lay
// out BasicPlayerInfos and the UI's player list: loaded and unloaded players, the local one, an empty slot, a name no
// longer readable, a list that is no list, unreadable memory, and names kept for players who went out of range.
#include "../client_players_core.h"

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
    using namespace client_players;
    const Layout layout{0x467890, 0x467898, 0x240, 0xc0, 0x10, 0x20, 0xa0, 0xa00, 8};
    CHECK(layout.complete());
    CHECK(!Layout{}.complete());
    Layout wrong = layout;
    wrong.info_bytes = 0xa0 * 32;  // another game: not 16 slots
    CHECK(!wrong.complete());

    const size_t ui_bytes = 0x4678a0;
    std::vector<uint8_t> memory(ui_bytes + 0xa00 + 16 * 0x240 + 4096);
    const uintptr_t base = 0x100000;  // where the fake memory is said to be
    const uintptr_t ui = base, infos = base + ui_bytes, records = infos + 0xa00, names = records + 16 * 0x240;
    const auto at = [&](uintptr_t address) { return memory.data() + (address - base); };
    const auto put = [&](uintptr_t address, const void* from, size_t n) { std::memcpy(at(address), from, n); };
    uintptr_t unreadable = 0;  // a read of this address fails
    const auto read = [&](void* to, uintptr_t from, size_t n) {
        if (from == unreadable || from < base || from + n > base + memory.size()) return false;
        std::memcpy(to, at(from), n);
        return true;
    };
    const auto put32 = [&](uintptr_t address, uint32_t v) { put(address, &v, 4); };
    const auto put64 = [&](uintptr_t address, uint64_t v) { put(address, &v, 8); };
    const auto slot = [&](uint32_t index, uint32_t entity, uint64_t account) {
        put32(infos + index * 0xa0, entity);
        put64(infos + index * 0xa0 + 8, account);
    };
    const auto record = [&](uint32_t index, uint32_t entity, float x, float y, float z, const std::string& name) {
        const uintptr_t r = records + index * 0x240, text = names + index * 300;
        put32(r, entity);
        const float where[3] = {x, y, z};
        put(r + layout.position, where, sizeof where);
        put(text, name.data(), name.size());
        put64(r + layout.name, name.empty() ? 0 : text);
        put64(r + layout.name + 8, name.size());
    };
    const auto name_of = [](const Player& p) { return std::string(p.name, p.name_len); };

    // the local player (1), a friend in range (3), a friend out of range (4), an empty slot between them
    put32(ui + layout.local, 1);
    put64(ui + layout.list, records);
    put64(ui + layout.count, 2);
    slot(0, 1, 101);
    slot(2, 3, 103);
    slot(3, 4, 104);
    record(0, 3, 100.5f, 20.f, 300.f, "Br\xc3\xa9n");
    record(1, 1, 1.f, 2.f, 3.f, "Aelin");

    Snapshot s;
    CHECK(collect(layout, ui, infos, read, &s));
    CHECK(s.count == 3);
    CHECK(s.player[0].entity == 1 && s.player[0].local && s.player[0].loaded && name_of(s.player[0]) == "Aelin" &&
          s.player[0].x == 1.f && s.player[0].z == 3.f);
    CHECK(s.player[1].entity == 3 && !s.player[1].local && s.player[1].loaded && name_of(s.player[1]) == "Br\xc3\xa9n" &&
          s.player[1].x == 100.5f && s.player[1].y == 20.f);
    CHECK(s.player[2].entity == 4 && !s.player[2].loaded && s.player[2].name_len == 0 && s.player[2].x == 0 &&
          s.player[2].account == 104);

    // a record for an entity that is in no slot (the game may list other things) is not a player
    record(2, 900, 5, 5, 5, "Not a player");
    put64(ui + layout.count, 3);
    CHECK(collect(layout, ui, infos, read, &s) && s.count == 3);
    put64(ui + layout.count, 2);

    // names are kept for who goes out of range, by account
    Names names_kept;
    CHECK(collect(layout, ui, infos, read, &s));
    names_kept.apply(&s);
    put64(ui + layout.count, 0);  // nobody loaded
    CHECK(collect(layout, ui, infos, read, &s) && s.count == 3 && !s.player[1].loaded && s.player[1].name_len == 0);
    names_kept.apply(&s);
    CHECK(name_of(s.player[1]) == "Br\xc3\xa9n" && !s.player[1].loaded && s.player[2].name_len == 0);
    slot(2, 3, 555);  // another player took the slot: not the old name
    CHECK(collect(layout, ui, infos, read, &s));
    names_kept.apply(&s);
    CHECK(s.player[1].account == 555 && s.player[1].name_len == 0);
    names_kept.clear();  // another world
    slot(2, 3, 103);
    CHECK(collect(layout, ui, infos, read, &s));
    names_kept.apply(&s);
    CHECK(s.player[1].name_len == 0);
    // more players than it keeps: the oldest go, nothing overflows
    for (uint64_t account = 1; account <= 200; ++account) {
        Snapshot one;
        one.count = 1;
        one.player[0].account = account;
        one.player[0].name_len = 1;
        one.player[0].name[0] = 'x';
        names_kept.apply(&one);
    }
    CHECK(names_kept.count == Names::kKept && names_kept.find(200) && !names_kept.find(1));
    put64(ui + layout.count, 2);

    // a name that is no name, and a long one
    record(0, 3, 100.5f, 20.f, 300.f, std::string(257, 'a'));
    CHECK(collect(layout, ui, infos, read, &s) && s.player[1].loaded && s.player[1].name_len == 0);
    std::string accents = "x";
    for (int i = 0; i < 100; ++i) accents += "\xc3\xa9";  // 201 bytes: byte 128 is inside a character
    record(0, 3, 100.5f, 20.f, 300.f, accents);
    CHECK(collect(layout, ui, infos, read, &s) && s.player[1].name_len == 127);

    // a list that is no list, unreadable memory, no objects
    put64(ui + layout.count, kListMax + 1);
    CHECK(!collect(layout, ui, infos, read, &s) && s.count == 0);
    put64(ui + layout.count, 2);
    put64(ui + layout.list, 0);
    CHECK(!collect(layout, ui, infos, read, &s));
    put64(ui + layout.list, records);
    unreadable = infos + 5 * 0xa0;
    CHECK(!collect(layout, ui, infos, read, &s) && s.count == 0);
    unreadable = records;  // one record unreadable: who it was for is not loaded, the rest stands
    CHECK(collect(layout, ui, infos, read, &s) && s.count == 3 && !s.player[1].loaded);
    unreadable = 0;
    CHECK(!collect(layout, 0, infos, read, &s));
    CHECK(!collect(layout, ui, 0, read, &s));

    std::printf("client_players_test: %d checks, %d failed\n", g_checks, g_fail);
    return g_fail ? 1 : 0;
}
