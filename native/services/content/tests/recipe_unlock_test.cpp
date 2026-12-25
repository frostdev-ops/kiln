// SPDX-License-Identifier: MIT
// A new recipe's "unlockedBy" (recipe_unlock.h): the words, a mod knowledge's id, the requirement's bytes and the client watch
// of "any of" pickups.
#include "../recipe_unlock.h"

#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

static int fails = 0;
#define CHECK(c)                                                    \
    do {                                                            \
        if (!(c)) {                                                 \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); \
            ++fails;                                                \
        }                                                           \
    } while (0)

using json = nlohmann::ordered_json;
namespace ru = kc::recipe_unlock;

static ru::Spec parsed(const char* text, bool* ok, std::string* err) {
    ru::Spec s;
    err->clear();
    *ok = ru::parse(json::parse(text), &s, err);
    return s;
}

static void words() {
    std::string err;
    bool ok = false;
    CHECK(parsed(R"({"unlock": "base"})", &ok, &err).kind == ru::Spec::Kind::None && ok);
    CHECK(parsed(R"({"unlockedBy": "start"})", &ok, &err).kind == ru::Spec::Kind::Start && ok);
    ru::Spec k = parsed(R"({"unlockedBy": "knowledge:horn_made", "unlock": "always"})", &ok, &err);
    CHECK(ok && k.kind == ru::Spec::Kind::Knowledge && k.knowledge == "horn_made" && k.words == "knowledge:horn_made");
    // "unlock" is read in any case, here as for a recipe without "unlockedBy"
    CHECK(parsed(R"({"unlockedBy": "start", "unlock": "Always"})", &ok, &err).kind == ru::Spec::Kind::Start && ok);
    CHECK((parsed(R"({"unlockedBy": "start", "unlock": "Base"})", &ok, &err), !ok));
    ru::Spec p = parsed(R"({"unlockedBy": "pickup:Material_T1_Wood_Logs"})", &ok, &err);
    CHECK(ok && p.kind == ru::Spec::Kind::Pickup && p.items.size() == 1 && p.items[0] == "Material_T1_Wood_Logs");
    p = parsed(R"({"unlockedBy": "pickup:a.b , 0x1234abcd"})", &ok, &err);
    CHECK(ok && p.items.size() == 2 && p.items[0] == "a.b" && p.items[1] == "0x1234abcd");
    for (const char* bad : {R"({"unlockedBy": 3})", R"({"unlockedBy": "always"})", R"({"unlockedBy": "knowledge:"})", R"({"unlockedBy": "pickup:"})",
                            R"({"unlockedBy": "pickup:a,,b"})", R"({"unlockedBy": "horn_made"})",
                            R"({"unlockedBy": "start", "unlock": "base"})"}) {
        parsed(bad, &ok, &err);
        CHECK(!ok);
        CHECK(err.find("\"unlockedBy\"") != std::string::npos);
    }
}

static void ids() {
    std::string err;
    uint32_t id = 0;
    // the same numbers managed NativeIds.Knowledge and questpack's derive_guid give
    CHECK(ru::mod_knowledge_id("unlock-test", "horn_made") == 0xbc20647bu);
    CHECK(ru::knowledge_id("horn_made", "unlock-test", &id, &err) && id == 0xbc20647bu);
    CHECK(ru::knowledge_id("other-mod:met", "unlock-test", &id, &err) && id == 0xf619a51au);
    CHECK(ru::knowledge_id("0x1234abcd", "m", &id, &err) && id == 0x1234abcdu);
    for (const char* bad : {"0x", "0x0", "0x1g", "0x123456789", "npc:NPC_Alchemist.unlock", "query:x", "quest:0x1", "line:a", "a:b:c", ""}) {
        err.clear();
        CHECK(!ru::knowledge_id(bad, "m", &id, &err));
        CHECK(err.find("\"unlockedBy\"") != std::string::npos);
    }
    CHECK(!ru::knowledge_id("k", "", &id, &err));
}

static ru::Layout layout() {
    ru::Layout L;
    L.id = 0, L.value = 4, L.compare = 8, L.type = 9, L.explicit_player = 10;
    L.greater = 0, L.less = 1, L.equals = 2, L.simple_count = 2, L.simple_flag = 3;
    return L;
}

static void bytes() {
    const ru::Layout L = layout();
    CHECK(L.fits(12) && !L.fits(8));
    uint8_t q[12];
    const auto check = [&](ru::Ask ask, uint32_t want_value, uint8_t op, uint8_t type, uint8_t explicit_player) {
        std::memset(q, 0, sizeof q);
        ru::write(q, L, ask, 0x11223344u);
        uint32_t id = 0, value = 0;
        std::memcpy(&id, q, 4);
        std::memcpy(&value, q + 4, 4);
        CHECK(id == 0x11223344u && value == want_value && q[8] == op && q[9] == type && q[10] == explicit_player);
    };
    check(ru::Ask::PickedUp, 1, 2, 3, 1);       // SimpleFlag, the Pickup bit, the player's own
    check(ru::Ask::Has, 0, 0, 2, 0);            // SimpleCount GreaterThan 0
    check(ru::Ask::Exists, 0xFFFFFFFFu, 1, 2, 0);  // SimpleCount LessThan max: any object that exists
}

// ---- the watch, over a fake kiln.knowledge ---------------------------------------------------------------------------
static std::vector<KilnKnowledgeQuery> g_watched;
static std::vector<uint8_t> g_states;
static uint64_t g_revision = 1;
static uint32_t g_status = KILN_KNOW_LOCAL_READY, g_watches = 0, g_unwatches = 0;

static KilnResult KILN_CALL fake_watch(KilnOwner, const KilnKnowledgeQuery* q, uint32_t n, uint32_t mode, uint64_t* out) {
    CHECK(mode == KILN_KNOW_MODE_PLAYER);
    g_watched.assign(q, q + n);
    g_states.assign(n, KILN_KNOW_LOCAL_UNMET);
    *out = ++g_watches;
    return KILN_OK;
}
static KilnResult KILN_CALL fake_read(uint64_t id, uint8_t* states, uint32_t cap, KilnKnowledgeLocalInfo* out) {
    CHECK(id == g_watches && cap >= g_states.size());
    std::memcpy(states, g_states.data(), g_states.size());
    out->status = g_status;
    out->revision = g_revision;
    return KILN_OK;
}
static KilnResult KILN_CALL fake_unwatch(uint64_t) {
    ++g_unwatches;
    return KILN_OK;
}

static void watch() {
    KilnKnowledgeApi api{};
    api.header.size = sizeof api;
    api.local_watch = fake_watch;
    api.local_read = fake_read;
    api.local_unwatch = fake_unwatch;
    alignas(4) uint32_t first = 0, second = 0, cleared = 0;
    first = 10, second = 20, cleared = 0;
    const auto list = [&] {
        return std::vector<ru::AnyRecipe>{{reinterpret_cast<uint8_t*>(&first), {10, 11}},
                                          {reinterpret_cast<uint8_t*>(&second), {20, 21, 22}},
                                          {reinterpret_cast<uint8_t*>(&cleared), {30, 31}}};
    };
    ru::AnyWatch w;
    CHECK(!w.step(&api, 7, 1, list));  // watches
    CHECK(g_watched.size() == 7 && g_watched[1].id == 11 && g_watched[1].type == KILN_KNOW_Q_FLAG && g_watched[1].player_only == 1 &&
          g_watched[1].compare_value == 1);
    g_states[1] = KILN_KNOW_LOCAL_MET;  // the first recipe's second item
    g_states[4] = KILN_KNOW_LOCAL_MET;  // the second recipe's third item (20, 21 before it unmet)
    g_states[5] = KILN_KNOW_LOCAL_MET;  // the cleared recipe: stays cleared
    CHECK(w.step(&api, 7, 1, list));
    CHECK(first == 11 && second == 22 && cleared == 0);
    CHECK(!w.step(&api, 7, 1, list));  // same revision: nothing
    g_revision = 2;
    g_states[0] = KILN_KNOW_LOCAL_MET;  // now the first item is met too: it wins
    CHECK(w.step(&api, 7, 1, list));
    CHECK(first == 10);
    // no world: nothing changes
    g_revision = 3, g_status = KILN_KNOW_LOCAL_NO_WORLD;
    CHECK(!w.step(&api, 7, 1, list) && first == 10);
    g_status = KILN_KNOW_LOCAL_READY;
    // the set of recipes moved: the old watch ends, a new one starts
    CHECK(!w.step(&api, 7, 2, list));
    CHECK(g_unwatches == 1 && g_watches == 2);
    // an older kiln.knowledge without the watch: nothing happens
    KilnKnowledgeApi old{};
    old.header.size = offsetof(KilnKnowledgeApi, local_watch);
    CHECK(!ru::AnyWatch().step(&old, 7, 1, list));
    CHECK(!ru::AnyWatch().step(nullptr, 7, 1, list));
}

int main() {
    words();
    ids();
    bytes();
    watch();
    std::printf("recipe-unlock-test: %s\n", fails ? "FAILED" : "ok");
    return fails ? 1 : 0;
}
