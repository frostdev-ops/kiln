// SPDX-License-Identifier: MIT
// A new recipe's "unlockedBy" (since 1.0): the words, the requirement they stand for, and the client watch of "any of" pickups.
//
//   "start"                      listed from the start: a requirement that always holds
//   "knowledge:<name>"           this mod's knowledge ("<mod>:<name>" another mod's, "0x<id>" any knowledge by its id)
//   "pickup:<item>[,<item>...]"  the player has picked up one of these items
//
// A game recipe's requirement is one keen::KnowledgeQueryData (one knowledge object compared to a value). An "any of" pickup is
// the query on one of its items: the client asks the game about all of them (kiln.knowledge local_watch) and puts the first one
// the player has into the recipe's requirement; only its id differs, one aligned word. Only the crafting menu reads it (the
// server never checks it).
#pragma once
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <string>
#include <utility>
#include <vector>

#include "../quests/kiln_knowledge.h"
#include "registry/sha1.h"

#include "nlohmann/json.hpp"

namespace kc::recipe_unlock {

struct Spec {
    enum class Kind : uint8_t { None, Start, Knowledge, Pickup };
    Kind kind = Kind::None;
    std::string knowledge;           // Knowledge: "<name>", "<mod>:<name>" or "0x<id>"
    std::vector<std::string> items;  // Pickup: any of these (names, "0x<id>", GUIDs: what an input takes)
    std::string words;               // as the definition wrote them, for reading back
};

inline constexpr const char* kForms = "\"start\", \"knowledge:<name>\" or \"pickup:<item>[,<item>...]\"";

// The definition's "unlockedBy"; "unlock" (the older key) may only be "always" or absent beside it. Kind None: no "unlockedBy".
inline bool parse(const nlohmann::ordered_json& j, Spec* out, std::string* err) {
    *out = {};
    const auto it = j.find("unlockedBy");
    if (it == j.end()) return true;
    auto fail = [&](const std::string& why) { return *err = "\"unlockedBy\": " + why, false; };
    if (!it->is_string()) return fail(std::string("must be ") + kForms);
    const std::string s = it->get<std::string>();
    if (const auto u = j.find("unlock"); u != j.end() && u->is_string()) {
        std::string old = u->get<std::string>();  // in any case, as a recipe without "unlockedBy" is read
        for (char& c : old)
            if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
        if (!old.empty() && old != "always")
            return fail("says what unlocks the recipe: leave \"unlock\" out (or \"always\"), not \"" + u->get<std::string>() + "\"");
    }
    out->words = s;
    if (s == "start") {
        out->kind = Spec::Kind::Start;
        return true;
    }
    if (s.rfind("knowledge:", 0) == 0) {
        out->knowledge = s.substr(10);
        if (out->knowledge.empty()) return fail("\"knowledge:\" needs a name");
        out->kind = Spec::Kind::Knowledge;
        return true;
    }
    if (s.rfind("pickup:", 0) == 0) {
        for (size_t at = 7;;) {
            const size_t comma = s.find(',', at);
            std::string item = s.substr(at, comma == std::string::npos ? std::string::npos : comma - at);
            while (!item.empty() && item.front() == ' ') item.erase(item.begin());
            while (!item.empty() && item.back() == ' ') item.pop_back();
            if (item.empty()) return fail("\"pickup:\" needs an item (several are separated by commas)");
            out->items.push_back(std::move(item));
            if (comma == std::string::npos) break;
            at = comma + 1;
        }
        out->kind = Spec::Kind::Pickup;
        return true;
    }
    return fail("\"" + s + "\": use " + kForms);
}

// The id of a mod's own knowledge: FNV-1a of the UUIDv5 of "<mod>:know:<name>" in game byte order, as
// native/services/quests/questpack.cpp (derive_guid) and managed NativeIds.Knowledge.
inline uint32_t mod_knowledge_id(const std::string& mod, const std::string& name) {
    // kiln-game-value: not a game value: Kiln's own UUID namespace (6f6d2a44-53c1-5c52-9d51-0a3c6e1f2b77)
    static constexpr uint8_t ns[16] = {0x6f, 0x6d, 0x2a, 0x44, 0x53, 0xc1, 0x5c, 0x52, 0x9d, 0x51, 0x0a, 0x3c, 0x6e, 0x1f, 0x2b, 0x77};  // RFC order
    const std::string text = mod + ":know:" + name;
    std::vector<uint8_t> in(ns, ns + 16);
    in.insert(in.end(), text.begin(), text.end());
    auto h = registry::Sha1().digest(in);
    h[6] = static_cast<uint8_t>((h[6] & 0x0f) | 0x50);
    h[8] = static_cast<uint8_t>((h[8] & 0x3f) | 0x80);
    // RFC (big-endian) to game order: the first three fields swap
    const uint8_t g[16] = {h[3], h[2], h[1], h[0], h[5], h[4], h[7], h[6], h[8], h[9], h[10], h[11], h[12], h[13], h[14], h[15]};
    uint32_t f = 0x811c9dc5u;
    for (const uint8_t b : g) f = (f ^ b) * 0x01000193u;
    return f;
}

// The id a "knowledge:" word names, for a definition of `mod`. Names of the game's own objects ("npc:", "quest:", "query:",
// "line:") are read from the running server only, which a joined client has not: not taken (an id is).
inline bool knowledge_id(const std::string& word, const std::string& mod, uint32_t* out, std::string* err) {
    auto fail = [&](const std::string& why) { return *err = "\"unlockedBy\": " + why, false; };
    if (word.rfind("0x", 0) == 0 || word.rfind("0X", 0) == 0) {
        char* end = nullptr;
        const unsigned long long v = word.size() > 2 ? std::strtoull(word.c_str() + 2, &end, 16) : 0;
        if (!end || *end || !v || v > 0xFFFFFFFFull) return fail("\"" + word + "\" is not a knowledge id");
        *out = static_cast<uint32_t>(v);
        return true;
    }
    for (const char* game : {"npc:", "quest:", "query:", "line:"})
        if (word.rfind(game, 0) == 0)
            return fail("\"" + word + "\": the game's knowledge is named by its id here (\"knowledge:0x...\", as Knowledge.Resolve gives it)");
    const size_t colon = word.find(':');
    const std::string owner = colon == std::string::npos ? mod : word.substr(0, colon);
    const std::string name = colon == std::string::npos ? word : word.substr(colon + 1);
    if (owner.empty()) return fail("\"" + word + "\": name the mod too (\"knowledge:<mod>:<name>\")");
    if (name.empty() || name.find(':') != std::string::npos) return fail("\"" + word + "\" is not a knowledge name");
    *out = mod_knowledge_id(owner, name);
    return true;
}

// Where the fields of keen::KnowledgeQueryData lie and the game's numbers for the enum names, from its reflection.
struct Layout {
    int64_t id = -1, value = -1, compare = -1, type = -1, explicit_player = -1;
    int64_t greater = -1, less = -1, equals = -1;                   // keen::CompareOperator
    int64_t simple_count = -1, simple_flag = -1;                    // keen::KnowledgeQueryDataType
    bool fits(size_t size) const {
        return id >= 0 && value >= 0 && compare >= 0 && type >= 0 && explicit_player >= 0 && greater >= 0 && less >= 0 && equals >= 0 &&
               simple_count >= 0 && simple_flag >= 0 && static_cast<size_t>(id) + 4 <= size && static_cast<size_t>(value) + 4 <= size &&
               static_cast<size_t>(compare) < size && static_cast<size_t>(type) < size && static_cast<size_t>(explicit_player) < size;
    }
};

enum class Ask : uint8_t { PickedUp, Has, Exists };

// The requirement into `q` (cleared by the caller): PickedUp = the item's knowledge has the Pickup flag (bit 0), the player's
// own; Has = the knowledge is set (a bool true, a counter above 0, any flag); Exists = always holds, on an object that exists.
inline void write(uint8_t* q, const Layout& L, Ask ask, uint32_t id) {
    const uint32_t value = ask == Ask::PickedUp ? 1u : ask == Ask::Has ? 0u : 0xFFFFFFFFu;
    const int64_t op = ask == Ask::PickedUp ? L.equals : ask == Ask::Has ? L.greater : L.less;
    std::memcpy(q + L.id, &id, 4);
    std::memcpy(q + L.value, &value, 4);
    q[L.compare] = static_cast<uint8_t>(op);
    q[L.type] = static_cast<uint8_t>(ask == Ask::PickedUp ? L.simple_flag : L.simple_count);
    q[L.explicit_player] = ask == Ask::PickedUp ? 1 : 0;
}

// ---- "any of" on a client ------------------------------------------------------------------------------------------

struct AnyRecipe {
    uint8_t* id_at = nullptr;   // the knowledgeOrQueryId of the recipe's requirement (4-byte aligned)
    std::vector<uint32_t> ids;  // the items it may stand on, in the definition's order
};

// One kiln.knowledge watch over every such recipe's items, redone when the recipes change. A requirement that no longer
// holds one of the recipe's own ids (a registry edit cleared it) is left alone.
class AnyWatch {
public:
    // `generation` moves with the set of recipes; `list` gives it then. True: a requirement changed (rebuild the menus).
    template <class List>
    bool step(const KilnKnowledgeApi* api, KilnOwner owner, uint64_t generation, List&& list) {
        if (!api || api->header.size < offsetof(KilnKnowledgeApi, local_unwatch) + sizeof(api->local_unwatch) || !api->local_watch ||
            !api->local_read || !api->local_unwatch)
            return false;
        if (generation != generation_) {
            if (watch_) api->local_unwatch(watch_);
            watch_ = 0, revision_ = 0, generation_ = generation;
            recipes_ = list();
            std::vector<KilnKnowledgeQuery> q;
            for (const AnyRecipe& r : recipes_)
                for (const uint32_t id : r.ids)
                    q.push_back(KilnKnowledgeQuery{id, 1, KILN_KNOW_CMP_EQUALS, KILN_KNOW_Q_FLAG, 1, 0});
            if (!q.empty() && api->local_watch(owner, q.data(), static_cast<uint32_t>(q.size()), KILN_KNOW_MODE_PLAYER, &watch_) != KILN_OK)
                watch_ = 0, generation_ = ~0ull;  // asked again on a later step
            return false;
        }
        if (!watch_) return false;
        size_t count = 0;
        for (const AnyRecipe& r : recipes_) count += r.ids.size();
        std::vector<uint8_t> states(count);
        KilnKnowledgeLocalInfo info{};
        info.size = sizeof info;
        if (api->local_read(watch_, states.data(), static_cast<uint32_t>(states.size()), &info) != KILN_OK) return false;
        if (info.status != KILN_KNOW_LOCAL_READY || info.revision == revision_) return false;
        revision_ = info.revision;
        bool changed = false;
        size_t at = 0;
        for (const AnyRecipe& r : recipes_) {
            uint32_t want = r.ids.empty() ? 0 : r.ids.front();
            for (size_t i = 0; i < r.ids.size(); ++i)
                if (states[at + i] == KILN_KNOW_LOCAL_MET) {
                    want = r.ids[i];
                    break;
                }
            at += r.ids.size();
            if (!r.id_at || !want) continue;
            std::atomic_ref<uint32_t> word(*reinterpret_cast<uint32_t*>(r.id_at));
            const uint32_t now = word.load(std::memory_order_relaxed);
            if (now == want) continue;
            bool ours = false;
            for (const uint32_t id : r.ids) ours |= id == now;
            if (!ours) continue;
            word.store(want, std::memory_order_release);
            changed = true;
        }
        return changed;
    }

private:
    uint64_t generation_ = ~0ull, watch_ = 0, revision_ = 0;
    std::vector<AnyRecipe> recipes_;
};

}  // namespace kc::recipe_unlock
