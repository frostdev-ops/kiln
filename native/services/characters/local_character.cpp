// SPDX-License-Identifier: MIT
// gate: binder playerState (the identity of the character this client plays, read for mods from the main menu's save system)
// kiln.characters on a game client: the character the player plays. The game keeps the selection in the main menu's
// save system (Pregame -> SaveSystem: selected slot, one CharacterRecord per slot); Start Play can free the pregame inside
// its own call, so it is read before each pregameState call and kept: the last read before a world is the character that
// entered it. The function is hooked only once somebody reads the character: Kiln.Host says at the start that an installed
// mod does (client_reads_internal.h), a native mod's first call counts too. Read only (docs/re/characters.md "The character
// on a client"; sigdb feature characters.local).
#include <windows.h>

#include <atomic>
#include <cstddef>
#include <cstring>
#include <mutex>

#include "../start_once.h"
#include "game_functions/emf.g.h"
#include "local_character.h"
#include "local_character_core.h"
#include "services/kiln_client.h"

namespace local_characters {
namespace {
namespace gf = kiln::gate::functions;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
Layout g_layout;
bool g_known = false;  // this build's selection can be read; set once at the start
kiln::StartOnce g_watch;
std::mutex g_mutex;
Pick g_pick;
bool g_have = false;

void logf(int level, const char* text) {
    if (g_api && g_api->log) g_api->log(g_owner, level, KilnStr{text, std::strlen(text)});
}

bool cst(const char* name, int64_t* out) { return g_api->constant && g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK; }

// SEH-guarded (no objects with destructors in here, as __try requires).
bool guarded_read(void* to, uintptr_t from, size_t n) {
    if (from < 0x10000) return false;
    __try {
        std::memcpy(to, reinterpret_cast<const void*>(from), n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void note(void* pregame) {
    Pick p;
    const bool read = read_selection(g_layout, reinterpret_cast<uintptr_t>(pregame), guarded_read, &p);
    const std::lock_guard lock(g_mutex);
    g_have = read;
    if (read) g_pick = p;
}

const KilnClientApi* client_api() {
    static std::atomic<const KilnClientApi*> client{nullptr};  // any thread
    const KilnClientApi* found = client.load(std::memory_order_acquire);
    if (!found && g_api && g_api->service) {
        found = static_cast<const KilnClientApi*>(
            g_api->service(KilnStr{KILN_CLIENT_SERVICE, sizeof(KILN_CLIENT_SERVICE) - 1}, KILN_CLIENT_VERSION));
        client.store(found, std::memory_order_release);
    }
    return found;
}

bool watch() {
    return g_known && g_watch.run([] {
        static gf::Subscription selection;
        selection = gf::emf::pregameState::before(
            gf::bound(), g_owner, [](gf::emf::pregameState::BeforeEvent& e) { note(e.stateMachine); }, /*priority=*/0,
            /*flags=*/0, "characters/selection");
        if (selection)
            logf(KILN_LOG_INFO, "characters: a mod reads the character this player plays: the main menu's selection is followed");
        else
            logf(KILN_LOG_WARN, "characters: the main menu's hook failed; a mod reads no local character");
        return static_cast<bool>(selection);
    });
}

}  // namespace

void initialize(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    if (!api->feature || !api->feature(KilnStr{"characters.local", 16})) return;  // a server, or a build not measured
    Layout l;
    const bool found = cst("menu/pregame.save2", &l.save2) && cst("menu/save2.selected_character", &l.selected) &&
                       cst("menu/save2.selected_character_valid", &l.selected_valid) && cst("menu/character.records", &l.records) &&
                       cst("menu/character.storage_stride", &l.stride) && cst("menu/character.record_size", &l.record_size) &&
                       cst("menu/character.record_name", &l.name) && cst("save/char_record.guid", &l.guid) && l.complete();
    const KilnGateFunctionsApi* gates = gf::bound() ? gf::bound() : gf::bind_from(api);
    if (!found || !gates || !gf::emf::pregameState::is_resolved(gates)) {
        logf(KILN_LOG_WARN, "characters: the character selection is not found on this build; a mod reads no local character");
        return;
    }
    g_layout = l;
    g_known = true;
}

void demand() { watch(); }

static_assert(sizeof(KilnCharacterLocal) == 160 && offsetof(KilnCharactersApi, local) == 56, "KilnCharacterLocal / local (Client.Character.cs)");
static_assert(sizeof(KilnCharacterLocal::name) == kNameCap && sizeof(KilnCharacterLocal::id) == sizeof(Pick::id));

KilnResult KILN_CALL local(KilnCharacterLocal* out) {
    if (!out || out->size < sizeof(KilnCharacterLocal)) return KILN_ERR_INVALID_ARGUMENT;
    const bool on = watch();
    const KilnClientApi* client = client_api();
    KilnClientState state{};
    state.size = sizeof state;
    if (!on || !client || client->state(&state) != KILN_OK) return KILN_ERR_UNAVAILABLE;
    if (state.session == KILN_SESSION_NONE) return KILN_ERR_NOT_FOUND;  // the main menu or loading
    const std::lock_guard lock(g_mutex);
    if (!g_have) return KILN_ERR_NOT_FOUND;
    out->session = state.client_session;
    out->slot = g_pick.slot;
    out->steam = g_pick.steam;
    std::memcpy(out->id, g_pick.id, sizeof out->id);
    out->name_len = g_pick.name_len;
    std::memcpy(out->name, g_pick.name, sizeof out->name);
    return KILN_OK;
}

}  // namespace local_characters
