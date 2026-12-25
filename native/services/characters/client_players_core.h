// SPDX-License-Identifier: MIT
// The players a game client knows of (sigdb feature characters.client_players; docs/re/characters.md). Portable: the host
// test drives it on a fake memory. Two things of the client world are read together:
//   - BasicPlayerInfos: 16 records, one per player slot; a record with an entity id is a player in the game.
//   - G38UiPlayData's player list (the game's name plates and map markers read it): a record per such player whose
//     character is in this client's world, with its position and its name.
// A player of the first without a record in the second is in the game but not loaded here.
#pragma once
#include <cstddef>
#include <cstdint>
#include <cstring>

#include "local_character_core.h"  // cut_utf8

namespace client_players {

inline constexpr uint32_t kSlots = 16;       // BasicPlayerInfos' records
inline constexpr uint64_t kListMax = 1024;   // more records than this is not the list
inline constexpr uint64_t kNameRead = 256;   // a longer "name" is not a name
inline constexpr size_t kNameCap = 128;

struct Layout {
    int64_t list = -1, count = -1;           // G38UiPlayData: the list's data pointer and count
    int64_t stride = -1;                     // one list record
    int64_t name = -1, position = -1;        // in a record: {char*, u64 length}; three floats, metres
    int64_t local = -1;                      // G38UiPlayData: the local player's entity id
    int64_t info_stride = -1, info_bytes = -1, info_account = -1;  // BasicPlayerInfos
    bool complete() const {
        return list >= 0 && count >= 0 && stride > 0 && name >= 0 && position >= 0 && local >= 0 && info_stride > 0 &&
               info_bytes == info_stride * static_cast<int64_t>(kSlots) && info_account >= 0 && name + 16 <= stride &&
               position + 12 <= stride && info_account + 8 <= info_stride;
    }
};

struct Player {
    uint32_t entity = 0;
    uint64_t account = 0;  // the game's account key of the slot: the same player through a session
    bool loaded = false, local = false;
    float x = 0, y = 0, z = 0;
    uint32_t name_len = 0;
    char name[kNameCap] = {};
};

struct Snapshot {
    uint32_t count = 0;
    Player player[kSlots];
};

// read(to, from, n): copies game memory, false where it can't. False: the two could not be read (the snapshot is empty).
template <class Read>
bool collect(const Layout& l, uintptr_t ui, uintptr_t infos, Read read, Snapshot* out) {
    out->count = 0;
    if (!ui || !infos || !l.complete()) return false;
    uint32_t local = 0;
    uint64_t data = 0, count = 0;
    if (!read(&local, ui + l.local, sizeof local) || !read(&data, ui + l.list, sizeof data) ||
        !read(&count, ui + l.count, sizeof count))
        return false;
    if (count > kListMax || (count && !data)) return false;
    for (uint32_t slot = 0; slot < kSlots; ++slot) {
        const uintptr_t info = infos + static_cast<uintptr_t>(slot * l.info_stride);
        Player p;
        if (!read(&p.entity, info, sizeof p.entity) || !read(&p.account, info + l.info_account, sizeof p.account)) {
            out->count = 0;
            return false;
        }
        if (!p.entity) continue;
        p.local = p.entity == local;
        for (uint64_t i = 0; i < count; ++i) {
            const uintptr_t record = static_cast<uintptr_t>(data) + static_cast<uintptr_t>(i * l.stride);
            uint32_t entity = 0;
            if (!read(&entity, record, sizeof entity)) continue;  // that one record only
            if (entity != p.entity) continue;
            float at[3] = {};
            if (!read(at, record + l.position, sizeof at)) continue;
            p.loaded = true;
            p.x = at[0], p.y = at[1], p.z = at[2];
            struct {
                uint64_t text, len;
            } view{};
            char text[kNameRead];
            if (read(&view, record + l.name, sizeof view) && view.text && view.len && view.len <= kNameRead &&
                read(text, static_cast<uintptr_t>(view.text), static_cast<size_t>(view.len)))
                p.name_len = local_characters::cut_utf8(text, view.len, p.name, kNameCap);
            break;
        }
        out->player[out->count++] = p;
    }
    return true;
}

// The names seen since the client's world started: a player out of range keeps the name this client saw. By account key,
// and only for the entity it was seen on: the same account can come back with another character.
struct Names {
    struct Entry {
        uint64_t account = 0;
        uint32_t entity = 0;
        uint32_t len = 0;
        char name[kNameCap] = {};
    };
    static constexpr uint32_t kKept = 64;
    Entry entry[kKept];
    uint32_t count = 0, next = 0;

    void clear() { count = next = 0; }
    Entry* find(uint64_t account) {
        for (uint32_t i = 0; i < count; ++i)
            if (entry[i].account == account) return &entry[i];
        return nullptr;
    }
    // Keeps the names the snapshot has and gives the ones it has seen to the players that came without.
    void apply(Snapshot* s) {
        for (uint32_t i = 0; i < s->count; ++i) {
            Player& p = s->player[i];
            if (!p.account) continue;  // no key: nothing to remember it by
            Entry* e = find(p.account);
            if (p.name_len) {
                if (!e) {
                    e = &entry[count < kKept ? count++ : next++ % kKept];
                    e->account = p.account;
                }
                e->entity = p.entity;
                e->len = p.name_len;
                std::memcpy(e->name, p.name, p.name_len);
            } else if (e && e->entity == p.entity) {
                p.name_len = e->len;
                std::memcpy(p.name, e->name, e->len);
            }
        }
    }
};

}  // namespace client_players
