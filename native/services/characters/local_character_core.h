// SPDX-License-Identifier: MIT
// The character selected in the game's main menu, read from the pregame's save system (sigdb feature characters.local;
// docs/re/characters.md). Portable: the host test drives it on a fake memory. The record is the game's CharacterRecord
// (name at record_name as {char* text, u64 length}, CharacterId at guid), slot id = storage << 8 | (index + 1).
#pragma once
#include <cstddef>
#include <cstdint>
#include <cstring>

namespace local_characters {

inline constexpr uint32_t kSlots = 16, kStorages = 2;  // the game's list: 16 character slots, local then Steam Cloud
inline constexpr uint64_t kNameRead = 256;            // a longer "name" is not a name
inline constexpr size_t kNameCap = 124;

struct Layout {
    int64_t save2 = -1;                                // Pregame -> SaveSystem*
    int64_t selected = -1, selected_valid = -1;        // SaveSystem: u16 slot id, u8 valid
    int64_t records = -1, stride = -1, record_size = -1;  // SaveSystem: the character records of each storage
    int64_t name = -1, guid = -1;                      // CharacterRecord
    bool complete() const {
        return save2 >= 0 && selected >= 0 && selected_valid >= 0 && records >= 0 && stride > 0 && record_size > 0 && name >= 0 &&
               guid >= 0;
    }
};

struct Pick {
    uint32_t slot = 0, steam = 0, name_len = 0;
    uint8_t id[16] = {};
    char name[kNameCap] = {};
};

// Copies at most `cap` bytes of UTF-8 without cutting a character in two; returns the count.
inline uint32_t cut_utf8(const char* from, uint64_t len, char* to, size_t cap) {
    size_t n = len < cap ? static_cast<size_t>(len) : cap;
    if (n < len)
        while (n > 0 && (static_cast<unsigned char>(from[n]) & 0xC0) == 0x80) --n;
    std::memcpy(to, from, n);
    return static_cast<uint32_t>(n);
}

// read(void* to, uintptr_t from, size_t n) -> bool. False: no character selected, or something unreadable or not as laid out.
// A record with no readable name still gives the id (name_len 0).
template <class Read>
bool read_selection(const Layout& layout, uintptr_t pregame, const Read& read, Pick* out) {
    uintptr_t save = 0;
    uint16_t slot_id = 0;
    uint8_t valid = 0;
    if (!layout.complete() || !pregame || !read(&save, pregame + layout.save2, sizeof save) || !save ||
        !read(&valid, save + layout.selected_valid, 1) || !valid || !read(&slot_id, save + layout.selected, sizeof slot_id))
        return false;
    const uint32_t storage = slot_id >> 8, index = slot_id & 0xFF;
    if (storage >= kStorages || index < 1 || index > kSlots) return false;
    const uintptr_t record = save + layout.records + storage * layout.stride + (index - 1) * layout.record_size;
    Pick p;
    p.slot = index;
    p.steam = storage;
    if (!read(p.id, record + layout.guid, sizeof p.id)) return false;
    bool zero = true;
    for (const uint8_t b : p.id) zero = zero && b == 0;
    if (zero) return false;  // an empty slot
    uintptr_t text = 0;
    uint64_t len = 0;
    if (read(&text, record + layout.name, sizeof text) && read(&len, record + layout.name + 8, sizeof len) && text && len > 0 &&
        len <= kNameRead) {
        char raw[kNameRead];
        if (read(raw, text, static_cast<size_t>(len)) && !std::memchr(raw, 0, static_cast<size_t>(len)))
            p.name_len = cut_utf8(raw, len, p.name, sizeof p.name);
    }
    *out = p;
    return true;
}

}  // namespace local_characters
