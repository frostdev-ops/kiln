// SPDX-License-Identifier: MIT
// kiln.ui.activity itself (activity.cpp) over a fake KilnApi: nothing runs until a mod reads, what cannot be read is
// unknown, and leaving a world empties what was sampled in it. Linux host: no game (stubs/windows.h maps __try to try).
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <string_view>

#include "activity.cpp"

#define CHECK(x)                                                        \
    do {                                                                \
        if (!(x)) {                                                     \
            std::fprintf(stderr, "%s:%d: %s\n", __FILE__, __LINE__, #x); \
            std::exit(1);                                               \
        }                                                               \
    } while (0)

namespace {

int lookups = 0, ticks = 0, warnings = 0;
KilnTickFn tick_fn = nullptr;
KilnUiScreen screen_now{};
bool screen_fails = false;
uint32_t side_now = KILN_SIDE_CLIENT, client_session = 1;
uintptr_t client_world = 0x10000;

// the game's memory: application -> client host -> game client, and the UI root -> owner
alignas(16) uint8_t app[0x40], host[0x40], client[0x80], root_object[0x40], ui_owner[0x80];
uintptr_t ui_root = 0;
uint16_t health = 100;

bool is(KilnStr s, const char* name) { return std::string_view(s.ptr, s.len) == name; }

KilnResult KILN_CALL fake_symbol(KilnStr name, uintptr_t* out) {
    ++lookups;
    if (!is(name, "ui/Root")) return KILN_ERR_NOT_FOUND;
    *out = reinterpret_cast<uintptr_t>(&ui_root);
    return KILN_OK;
}

KilnResult KILN_CALL fake_constant(KilnStr name, int64_t* out) {
    ++lookups;
    if (is(name, "ui/root.owner")) *out = 0x10;
    else if (is(name, "ui/owner.text_input")) *out = 0x20;
    else if (is(name, "ui/owner.menu_tab")) *out = 0x21;
    else if (is(name, "clientitems/app.client_host")) *out = 0x8;
    else if (is(name, "clientitems/host.client")) *out = 0x10;
    else if (is(name, "ui/client.area_ready")) *out = 0x30;
    else return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}

// keen::HudScreenType
struct Name {
    const char* text;
    int64_t value;
};
constexpr Name kHud[] = {{"Invalid", 0}, {"InGame", 1}, {"SystemMenu", 2}, {"InGameMenu", 4}, {"Map", 5}, {"NoUi", 51}};
int hud_type_object = 0;

const KilnType* KILN_CALL fake_type_by_name(KilnStr) { return reinterpret_cast<const KilnType*>(&hud_type_object); }
KilnResult KILN_CALL fake_type_info(const KilnType*, KilnTypeInfo* out) {
    out->kind = KILN_TYPE_ENUM;
    out->field_count = sizeof kHud / sizeof *kHud;
    return KILN_OK;
}
KilnResult KILN_CALL fake_type_enum(const KilnType*, uint32_t i, KilnStr* name, int64_t* value) {
    *name = KilnStr{kHud[i].text, std::strlen(kHud[i].text)};
    *value = kHud[i].value;
    return KILN_OK;
}

KilnEntity KILN_CALL fake_local_player() { return 7; }
KilnResult KILN_CALL fake_scan(const KilnEntity*, uint32_t, uint32_t, KilnPlayerSnapshot* out) {
    out->has_vitals = 1;
    out->health_max = 100;
    out->health = health;
    return KILN_OK;
}

KilnTypesApi types_table{};
KilnPlayerStateApi players_table{};

const void* KILN_CALL fake_service(KilnStr name, uint32_t) {
    ++lookups;
    if (is(name, KILN_TYPES_SERVICE)) return &types_table;
    if (is(name, KILN_PLAYERSTATE_SERVICE)) return &players_table;
    return nullptr;
}

uint32_t KILN_CALL fake_side() { return side_now; }

KilnResult KILN_CALL fake_session(KilnSessionInfo* out) {
    out->side = side_now;
    out->worlds[KILN_WORLD_CLIENT] = client_world;
    out->sessions[KILN_WORLD_CLIENT] = client_session;
    return KILN_OK;
}

KilnResult KILN_CALL fake_subscribe(KilnOwner, uint32_t kind, int32_t phase, KilnTickFn fn, void*, KilnHandle* out) {
    CHECK(kind == KILN_WORLD_CLIENT && phase == KILN_TICK_PRE);
    ++ticks;
    tick_fn = fn;
    *out = 1;
    return KILN_OK;
}

void step() {
    KilnTickInfo info{};
    info.size = sizeof info;
    tick_fn(&info, nullptr);
}

KilnUiActivity read() {
    KilnUiActivity a{};
    a.size = sizeof a;
    CHECK(kui::activity_table()->read(&a) == KILN_OK);
    return a;
}

}  // namespace

namespace kui {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 3;
std::atomic<bool> g_menu_open{false}, g_text_input{false};
bool g_capturing = false;
void logf(int level, const char*, ...) { warnings += level == KILN_LOG_WARN; }
KilnResult game_screen(KilnUiScreen* out) {
    if (screen_fails) return KILN_ERR_UNAVAILABLE;
    *out = screen_now;
    return KILN_OK;
}
}  // namespace kui

int main() {
    namespace hook = kiln::gate::functions::ui::commandLoop;
    static KilnApi api{};
    api.size = sizeof api;
    api.symbol = &fake_symbol;
    api.constant = &fake_constant;
    api.service = &fake_service;
    api.side = &fake_side;
    api.session = &fake_session;
    api.subscribe_world_tick = &fake_subscribe;
    kui::g_api = &api;

    types_table.header = {sizeof types_table, KILN_TYPES_VERSION};
    types_table.type_by_name = &fake_type_by_name;
    types_table.type_info = &fake_type_info;
    types_table.type_enum = &fake_type_enum;
    players_table.header = {sizeof players_table, 1};
    players_table.scan = &fake_scan;
    players_table.local_player = &fake_local_player;

    const auto put = [](uint8_t* base, size_t at, const void* target) {
        const uintptr_t v = reinterpret_cast<uintptr_t>(target);
        std::memcpy(base + at, &v, sizeof v);
    };
    put(app, 0x8, host);
    put(host, 0x10, client);
    put(root_object, 0x10, ui_owner);
    put(ui_owner, 0, ui_owner);  // the owner's vtable word
    ui_root = reinterpret_cast<uintptr_t>(root_object);
    client[0x30] = 1;

    // publishing the table is all that happens at load: no lookup, no hook, no world tick
    CHECK(kui::activity_table() != nullptr);
    CHECK(lookups == 0 && ticks == 0 && hook::hooks == 0);

    // a dedicated server, and a client whose screens cannot be read, say unavailable and start nothing
    KilnUiActivity a{};
    a.size = sizeof a;
    side_now = 0;
    CHECK(kui::activity_table()->read(&a) == KILN_ERR_UNAVAILABLE && a.kind == KILN_UI_ACTIVITY_UNKNOWN);
    side_now = KILN_SIDE_CLIENT;
    screen_fails = true;
    CHECK(kui::activity_table()->read(&a) == KILN_ERR_UNAVAILABLE);
    screen_fails = false;
    CHECK(ticks == 0 && hook::hooks == 0);
    a.size = 4;
    CHECK(kui::activity_table()->read(&a) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(kui::activity_table()->read(nullptr) == KILN_ERR_INVALID_ARGUMENT);

    // the first read starts it, once
    screen_now.available = 1;
    screen_now.ui_state = KILN_UI_STATE_PLAY;
    screen_now.hud_screen = 1;
    KilnUiActivity now = read();
    CHECK(ticks == 1 && hook::hooks == 1);
    CHECK(now.kind == KILN_UI_ACTIVITY_UNKNOWN && now.area_loaded == KILN_UI_AREA_UNKNOWN);  // nothing sampled yet
    read();
    CHECK(ticks == 1 && hook::hooks == 1);

    const hook::BeforeEvent ev{app};
    hook::callback(ev);
    step();
    now = read();
    CHECK(now.kind == KILN_UI_ACTIVITY_PLAYING && now.area_loaded == KILN_UI_AREA_LOADED);

    client[0x30] = 0;
    step();
    now = read();
    CHECK(now.kind == KILN_UI_ACTIVITY_LOADING && now.area_loaded == KILN_UI_AREA_NOT_LOADED);
    client[0x30] = 1;

    ui_owner[0x20] = 1;  // a game text field
    step();
    CHECK(read().kind == KILN_UI_ACTIVITY_TYPING);
    ui_owner[0x20] = 0;

    screen_now.hud_screen = 4;  // the tabbed menu, on the map tab
    ui_owner[0x21] = 1;
    step();
    CHECK(read().kind == KILN_UI_ACTIVITY_MAP);
    ui_owner[0x21] = 3;
    step();
    CHECK(read().kind == KILN_UI_ACTIVITY_MENU);
    screen_now.hud_screen = 5;
    CHECK(read().kind == KILN_UI_ACTIVITY_MAP);
    screen_now.hud_screen = 51;  // the interface hidden: still playing
    CHECK(read().kind == KILN_UI_ACTIVITY_PLAYING);
    screen_now.hud_screen = 0;
    CHECK(read().kind == KILN_UI_ACTIVITY_PLAYING);
    screen_now.hud_screen = 1;
    kui::g_capturing = true;  // a Kiln window
    CHECK(read().kind == KILN_UI_ACTIVITY_MENU);
    kui::g_capturing = false;

    health = 0;
    step();
    CHECK(read().kind == KILN_UI_ACTIVITY_DEAD);
    health = 100;
    step();

    // leaving the world: nothing sampled in it holds, in the menu or in the next world before its first step
    client_world = 0;
    now = read();
    CHECK(now.kind == KILN_UI_ACTIVITY_UNKNOWN && now.area_loaded == KILN_UI_AREA_UNKNOWN);
    client_world = 0x20000;
    client_session = 2;
    now = read();
    CHECK(now.kind == KILN_UI_ACTIVITY_UNKNOWN && now.area_loaded == KILN_UI_AREA_UNKNOWN);
    screen_now.ui_state = KILN_UI_STATE_PREGAME;
    screen_now.hud_screen = 0;
    CHECK(read().kind == KILN_UI_ACTIVITY_MAIN_MENU);
    CHECK(ticks == 1 && hook::hooks == 1 && warnings == 0);
    std::puts("activity_test: ok");
    return 0;
}
