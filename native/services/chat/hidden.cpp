// SPDX-License-Identifier: MIT
// gate: binder chat (kiln.chat's hidden lines: lines of type 255 read off chat.chatLogAdd on both sides; a server's are added through chat.cpp's ChatLogAdd, a game client's leave through the game's own chat command)
// gate: raw-function chatui/ClientReceiveAddLine (call-site return address anchor for the caller check; all game functions via kiln.gate.functions)
//
// kiln.chat's hidden lines, the game side. The wire form and every limit are in hidden_lines.h; docs/re/chat.md "Hidden
// lines" has the path, docs/kiln/services/chat.md what a mod and a player see.
//
// Credit: GreeneyeDS's MIT mods (Radiance and Deshrouded src/hidden_chat.h, Copyright (c) 2026 Greeneye0) found the path:
// the chat command with line type 255, the game client's "text chat allowed" byte turned on around it, and reading the
// line back off ChatLogAdd. Kiln reads every value of it per build (sigdb) instead of compiling them in.
//
//  - A game client sends from its per-frame UI command loop: a chat command (type 255) handed to UiDispatch, as
//    kiln.items.client sends its moves. The client puts it in its outbox and the server receives it like a typed line.
//  - A server receives it in the receive loop's ChatLogAdd, and its send step passes it to every player. A server
//    subscriber may keep its channel to itself; the server's setting may drop every hidden line.
//  - A client gets it in its server-line handler's ChatLogAdd (chatui/ClientReceiveAddLine). While a mod uses hidden
//    lines in this game, such a line is kept out of the client's chat and read after the client world's step.
//
// Nothing is hooked, read or changed until a mod subscribes or sends (chat.cpp's own link on ChatLogAdd is there for
// players' lines; a line of type 255 passes it untouched).
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstdarg>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

#include "../owner_retire.h"
#include "game_functions/ui.g.h"
#include "hidden.h"
#include "hidden_lines.h"
#include "kiln_call_site.hpp"
#include "kiln_hook.hpp"
#include "services/kiln_hooks.h"

namespace khidden {
namespace {
namespace gf = kiln::gate::functions;
namespace hl = kiln::hidden;
using AddEvent = gf::chat::chatLogAdd::BeforeEvent;

struct ChatResult {
    uint8_t code;
    uint8_t pad[3];
    uint32_t value;
};
struct StrView {
    const char* data;
    uint64_t size;
};

// The game's UI command: the text at +2, its length after it.
constexpr size_t kCommandBytes = 0x420;  // kiln-game-value: not a game value: Kiln's own buffer around it, checked against chat/cmd.tail
constexpr uint32_t kRosterSlots = 16;    // BasicPlayerInfos' records
constexpr uint64_t kSweepMs = 1000;      // how often half messages of players who left are looked for

struct Sub {
    KilnHandle handle;
    KilnOwner owner;
    uint32_t side;
    bool keep;
    std::string channel;
    KilnChatHiddenFn fn;
    void* user;
    std::atomic<bool> live{true};
};
struct ServerOut {
    uint32_t connection;
    std::string line;
};
// What a game client's build must give (sigdb feature chat.hidden).
struct Layout {
    int64_t command = -1;                                              // the chat command's id in UiDispatch
    int64_t tail = -1;                                                 // the command's text length is at tail - 2
    int64_t allowed = -1;                                              // game client: "text chat allowed", a byte
    int64_t own = -1;                                                  // game client: its own connection handle, u32
    int64_t app_host = -1, host_client = -1;                           // application -> client host -> game client
    int64_t roster_stride = -1, roster_bytes = -1, roster_account = -1;  // BasicPlayerInfos (optional: the sender's entity)
};

Host g_host;
Layout g_layout;
uintptr_t g_client_ret = 0;  // the return point of the client's server-line handler's ChatLogAdd call
uintptr_t g_add = 0;         // ChatLogAdd
bool g_is_client = false;    // this process is a game client (which may host a world)
bool g_client_ready = false;
char g_client_why[128] = "this game build lacks feature chat.hidden";  // set before the first use, then by a latch

std::mutex g_mutex;  // the subscriptions, queues, flood and reassembly state, and g_client_why after start
std::vector<std::shared_ptr<Sub>> g_subs;
hl::Inbox g_server_in, g_client_in;
hl::Flood g_server_flood, g_client_flood;
hl::Reassembler g_server_parts, g_client_parts;
hl::Present g_client_senders;  // the senders of the client's half messages
hl::SendQueue<ServerOut> g_server_out(hl::kServerBurst, hl::kServerPerSecond, hl::kServerWaiting);
hl::SendQueue<std::string> g_client_out(hl::kClientBurst, hl::kClientPerSecond, hl::kClientWaiting);
hl::Sent g_sent_lines;

std::atomic<uint32_t> g_server_subs{0};
std::atomic<bool> g_client_used{false};  // a mod uses hidden lines in this game client (stays on)
std::atomic<bool> g_server_refuses{false}, g_client_refused{false}, g_client_off{false};
std::atomic<uint32_t> g_server_in_n{0}, g_client_in_n{0}, g_server_waiting{0}, g_client_waiting{0};
std::atomic<uint32_t> g_server_open{0}, g_client_open{0};  // half messages
std::atomic<uint32_t> g_own{0};                            // this game client's connection handle, 0: not known
std::atomic<uint64_t> g_sent{0}, g_received{0}, g_dropped{0};
std::atomic<uint32_t> g_message{1};
std::atomic<uint64_t> g_next_handle{0x4849444400000001ull};  // "HIDD"

std::mutex g_install_mutex;
bool g_loop_in = false, g_tick_in = false, g_world_in = false;

void logf(int32_t level, const char* fmt, ...) {
    char buf[768];
    va_list ap;
    va_start(ap, fmt);
    int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if (static_cast<size_t>(n) >= sizeof buf) n = sizeof buf - 1;
    g_host.api->log(g_host.owner, level, KilnStr{buf, static_cast<size_t>(n)});
}

KilnStr str(const char* s) { return KilnStr{s, std::strlen(s)}; }
uint64_t now_ms() { return GetTickCount64(); }

// ---- guarded game reads and the one write (no C++ objects with destructors inside __try) ----
bool guarded_copy(void* dst, const void* src, size_t n) {
    __try {
        std::memcpy(dst, src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool guarded_byte(uintptr_t address, uint8_t value) {
    __try {
        *reinterpret_cast<uint8_t*>(address) = value;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool guarded_call(KilnChatHiddenFn fn, const KilnChatHidden* m, void* user, unsigned long* code) {
    __try {
        fn(m, user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

uintptr_t client_world() {
    const KilnApi* api = g_host.api;
    const bool has = api->size >= offsetof(KilnApi, session) + sizeof(api->session) && api->world;
    return has ? api->world(KILN_WORLD_CLIENT) : 0;
}

bool client_refused() {
    return g_client_refused.load() || (g_server_refuses.load() && g_host.hosting());  // the host's own setting
}

void latch_client_off(const char* why) {
    g_client_off = true;
    {
        std::lock_guard lock(g_mutex);
        std::snprintf(g_client_why, sizeof g_client_why, "%s", why);
        g_client_out.clear();
        g_client_waiting = 0;
    }
    logf(KILN_LOG_WARN, "chat: hidden lines of this game client are off: %s", why);
}

// ---- arriving lines (chat.cpp's before-subscriber on ChatLogAdd) ----
bool read_line(const AddEvent& ev, std::string* text) {
    StrView v{};
    if (!ev.text || !guarded_copy(&v, ev.text, sizeof v) || !v.data || !v.size || v.size > hl::kPlainLine) return false;
    text->resize(static_cast<size_t>(v.size));
    return guarded_copy(text->data(), v.data, static_cast<size_t>(v.size));
}
// The line is not added: ChatLogAdd's success result, its function not called.
void take_out(AddEvent& ev) {
    ChatResult ok{};
    if (ev.resultOut) guarded_copy(ev.resultOut, &ok, sizeof ok);
    ev.cancel(ev.resultOut);
}

// Is this the client's server-line handler's call? As kiln.ui's chat log asks it (chat_log.cpp from_client_receive).
bool client_receive_call(uintptr_t ret) {
    if (!g_client_ret) return false;
    if (ret == g_client_ret) return true;
    const auto* h = kiln::hooks_v2(g_host.api);
    const bool readable = h && h->header.size >= offsetof(KilnHooksApi, read_original) + sizeof(h->read_original) && h->read_original;
    const uintptr_t site = kiln::game_call_of(ret, g_add, [&](uintptr_t at, void* out, size_t n) {
        return readable && h->read_original(at, out, n) == KILN_OK;
    });
    return site != ret && site == g_client_ret;
}

void server_line(AddEvent& ev) {
    if (g_server_refuses.load(std::memory_order_relaxed)) {  // the server's setting: nobody gets it
        ++g_dropped;
        take_out(ev);
        return;
    }
    std::string text;
    hl::Line line;
    if (!read_line(ev, &text) || !hl::parse(text, &line)) return;  // not one a mod could hear: the game's, as it is
    bool keep = false;
    {
        std::lock_guard lock(g_mutex);
        bool wanted = false;
        for (const auto& s : g_subs)
            if (s->side == KILN_SIDE_SERVER && s->channel == line.channel && s->live.load())
                wanted = true, keep = keep || s->keep;
        if (!wanted) return;
        if (g_server_flood.take(ev.connection, now_ms()) &&
            g_server_in.push(hl::In{ev.connection, ev.account, std::move(text)}))  // `line` points into it no more
            g_server_in_n = static_cast<uint32_t>(g_server_in.size());
        else
            ++g_dropped;
    }
    if (keep) take_out(ev);
}

void client_line(AddEvent& ev) {
    std::string text;
    const bool read = read_line(ev, &text);
    take_out(ev);  // never shown as chat
    if (!read) return;
    std::lock_guard lock(g_mutex);
    if (g_client_flood.take(ev.connection, now_ms()) &&
        g_client_in.push(hl::In{ev.connection, ev.account, std::move(text)}))
        g_client_in_n = static_cast<uint32_t>(g_client_in.size());
    else
        ++g_dropped;
}

// ---- delivery ----
void deliver(uint32_t side, uint32_t connection, uint64_t account, KilnEntity entity, uint32_t from, std::string_view channel,
             std::string_view data) {
    std::vector<std::shared_ptr<Sub>> subs;
    {
        std::lock_guard lock(g_mutex);
        for (const auto& s : g_subs)
            if (s->side == side && s->channel == channel && s->live.load()) subs.push_back(s);
    }
    if (subs.empty()) return;
    ++g_received;
    KilnChatHidden m{};
    m.size = sizeof m;
    m.side = side;
    m.from = from;
    m.connection = connection;
    m.entity = entity;
    m.account = account;
    m.channel = KilnStr{channel.data(), channel.size()};
    m.data = KilnStr{data.data(), data.size()};
    for (const auto& s : subs) {
        if (!s->live.load()) continue;  // gone since the list was copied
        unsigned long code = 0;
        if (guarded_call(s->fn, &m, s->user, &code)) continue;
        s->live.store(false);
        logf(KILN_LOG_ERROR, "chat: a hidden-line subscriber faulted (0x%08lx) and was removed", code);
    }
}

// Records of the client world's players: which entity has which account. False: not readable.
struct Roster {
    uint32_t count = 0;
    uint32_t entity[kRosterSlots] = {};
    uint64_t account[kRosterSlots] = {};
    KilnEntity of(uint64_t a) const {  // 0: no such player, or a line without an account
        for (uint32_t i = 0; a && i < count; ++i)
            if (account[i] == a) return entity[i];
        return 0;
    }
};
bool read_roster(Roster* out) {
    const Layout& l = g_layout;
    const KilnApi* api = g_host.api;
    const uintptr_t world = client_world();
    if (!world || l.roster_account < 0 || l.roster_stride <= 0 || l.roster_bytes != l.roster_stride * kRosterSlots ||
        !api->singleton)
        return false;
    const uintptr_t infos = api->singleton(world, str("BasicPlayerInfos"));
    if (!infos) return false;
    for (uint32_t i = 0; i < kRosterSlots; ++i) {
        const uintptr_t record = infos + static_cast<uintptr_t>(i * l.roster_stride);
        uint32_t entity = 0;
        uint64_t account = 0;
        if (!guarded_copy(&entity, reinterpret_cast<const void*>(record), sizeof entity) ||
            !guarded_copy(&account, reinterpret_cast<const void*>(record + static_cast<uintptr_t>(l.roster_account)), sizeof account))
            return false;
        if (!entity) continue;
        out->entity[out->count] = entity;
        out->account[out->count++] = account;
    }
    return true;
}

void KILN_CALL on_client_post(const KilnTickInfo*, void*) {
    if (!g_client_in_n.load(std::memory_order_relaxed) && !g_client_open.load(std::memory_order_relaxed)) return;
    std::vector<hl::In> in;
    {
        std::lock_guard lock(g_mutex);
        in = g_client_in.take();
        g_client_in_n = 0;
    }
    const uint64_t now = now_ms();
    Roster roster;
    const bool known = read_roster(&roster);
    const uint32_t own = g_own.load();
    for (const hl::In& i : in) {
        hl::Line line;
        if (!hl::parse(i.text, &line)) {
            ++g_dropped;
            continue;
        }
        const hl::From from = hl::from_of(i.connection, own, [&] {
            std::lock_guard lock(g_mutex);
            return g_sent_lines.take(i.text, now);
        });
        std::string whole;
        std::string_view data = line.text;
        if (line.framed) {
            // an echo's parts, a server's answer and another player's never mix, whatever their message numbers
            const uint64_t key = uint64_t{i.connection} | (uint64_t{static_cast<uint32_t>(from)} << 32);
            std::lock_guard lock(g_mutex);
            g_client_senders.heard(i.connection, i.account);
            const bool done = g_client_parts.add(key, line, now, &whole);
            g_client_open = static_cast<uint32_t>(g_client_parts.open());
            if (!done) continue;
            data = whole;
        }
        deliver(KILN_SIDE_CLIENT, i.connection, i.account, known ? roster.of(i.account) : 0, static_cast<uint32_t>(from),
                line.channel, data);
    }
    static uint64_t swept = 0;  // the client world's thread's
    if (!g_client_open.load() || now - swept < kSweepMs) return;
    swept = now;
    std::lock_guard lock(g_mutex);
    if (known) {  // a sender who left takes its half messages along
        const std::vector<uint32_t> left = g_client_senders.left([&](uint64_t account) { return roster.of(account) != 0; });
        g_client_parts.forget(
            [&](uint64_t key) { return std::find(left.begin(), left.end(), static_cast<uint32_t>(key)) != left.end(); });
    }
    g_client_parts.expire(now);
    g_client_open = static_cast<uint32_t>(g_client_parts.open());
    if (!g_client_open.load()) g_client_senders.clear();
}

// ---- a game client's lines going out ----
void send_command(uintptr_t client, const std::string& line) {
    alignas(16) uint8_t cmd[kCommandBytes] = {};
    cmd[0] = static_cast<uint8_t>(g_layout.command);
    cmd[1] = hl::kLineType;
    std::memcpy(cmd + 2, line.data(), line.size());  // at most kPlainLine, the room before the length
    const auto length = static_cast<uint16_t>(line.size());
    std::memcpy(cmd + g_layout.tail - 2, &length, sizeof length);
    // The game's chat command goes nowhere with text chat off: allow it for this one command, then put it back.
    const uintptr_t allowed = client + static_cast<uintptr_t>(g_layout.allowed);
    uint8_t before = 0;
    if (!guarded_copy(&before, reinterpret_cast<const void*>(allowed), 1) || !guarded_byte(allowed, 1))
        return latch_client_off("the game client's text chat setting could not be reached");
    const auto res = gf::ui::dispatchCommand::call(g_host.owner, reinterpret_cast<void*>(client), cmd);
    guarded_byte(allowed, before);
    if (!res.ok()) return latch_client_off("the game's UI dispatcher failed on a hidden line");
    ++g_sent;
}

// At the start of a run of the UI command loop (the main thread): at most one waiting line goes to the game.
void on_command_loop(uintptr_t app) {
    uintptr_t host = 0, client = 0;
    if (!app || !guarded_copy(&host, reinterpret_cast<const void*>(app + static_cast<uintptr_t>(g_layout.app_host)), sizeof host) ||
        !host || !guarded_copy(&client, reinterpret_cast<const void*>(host + static_cast<uintptr_t>(g_layout.host_client)), sizeof client))
        client = 0;
    uint32_t own = 0;
    if (client && !guarded_copy(&own, reinterpret_cast<const void*>(client + static_cast<uintptr_t>(g_layout.own)), sizeof own))
        own = 0;
    g_own = own;
    if (!g_client_waiting.load(std::memory_order_relaxed) || !client || g_client_off.load()) return;
    if (!g_host.api->on_world_thread(KILN_WORLD_CLIENT) || !client_world()) return;
    const uint64_t now = now_ms();
    std::string line;
    {
        std::lock_guard lock(g_mutex);
        if (client_refused()) {
            g_dropped += g_client_out.size();
            g_client_out.clear();
            g_client_waiting = 0;
            return;
        }
        if (!g_client_out.pop(now, &line)) return;
        g_client_waiting = static_cast<uint32_t>(g_client_out.size());
        g_sent_lines.add(line, now);  // before it leaves: its echo is known whenever it comes
    }
    send_command(client, line);
}

void KILN_CALL on_client_world(const KilnWorldEvent* ev, void*) {
    if (!ev || ev->kind != KILN_WORLD_CLIENT || ev->event != KILN_WORLD_STOPPING) return;
    std::lock_guard lock(g_mutex);
    g_client_in.clear();
    g_client_out.clear();
    g_client_parts.clear();
    g_client_flood.clear();
    g_client_senders.clear();
    g_sent_lines.clear();
    g_client_in_n = g_client_waiting = g_client_open = 0;
    g_own = 0;
    g_client_refused = false;  // the next server says for itself
}

// The first client use: the command loop, the client world's step and ChatLogAdd are followed from here on. What cannot be
// followed is said once, and hidden_status keeps the reason; it is not tried again at every call.
bool ensure_client() {
    std::lock_guard lock(g_install_mutex);
    if (!g_client_ready) return false;
    if (g_client_used.load()) return true;
    if (g_client_off.load()) return false;
    const KilnApi* api = g_host.api;
    if (!g_loop_in) {
        auto sub = gf::ui::commandLoop::before(
            g_host.owner,
            [](const gf::ui::commandLoop::BeforeEvent& ev) { on_command_loop(reinterpret_cast<uintptr_t>(ev.application)); }, 0);
        if (!sub) {
            latch_client_off("the game's UI command loop could not be hooked");
            return false;
        }
        (void)sub.detach();
        g_loop_in = true;
    }
    KilnHandle h = 0;
    if (!g_tick_in)
        g_tick_in = api->subscribe_world_tick(g_host.owner, KILN_WORLD_CLIENT, KILN_TICK_POST, &on_client_post, nullptr, &h) ==
                    KILN_OK;
    if (!g_world_in) g_world_in = api->subscribe_world(g_host.owner, &on_client_world, nullptr, &h) == KILN_OK;
    if (!g_tick_in || !g_world_in || !g_host.need_add_hook()) {
        latch_client_off("the client world or the game's chat could not be followed");
        return false;
    }
    g_client_used = true;
    return true;
}

void resolve_client() {
    const KilnApi* api = g_host.api;
    auto cst = [&](const char* name, int64_t* out) { return api->constant(str(name), out) == KILN_OK; };
    if (!api->feature(str("chat.hidden"))) return;
    Layout l;
    const bool consts = cst("chat/cmd.send_chat", &l.command) && cst("chat/cmd.tail", &l.tail) &&
                        cst("chat/client.allowed", &l.allowed) && cst("chat/client.local_handle", &l.own) &&
                        cst("clientitems/app.client_host", &l.app_host) && cst("clientitems/host.client", &l.host_client);
    const bool sane = consts && l.command > 0 && l.command < 256 && l.tail - 2 == static_cast<int64_t>(2 + hl::kPlainLine) &&
                      l.tail <= static_cast<int64_t>(kCommandBytes) &&
                      l.allowed > 0 && l.own > 0;
    const bool has_api = api->size >= offsetof(KilnApi, session) + sizeof(api->session) && api->world && api->on_world_thread &&
                         api->subscribe_world_tick && api->subscribe_world;
    if (!sane || !has_api || !gf::ui::commandLoop::is_resolved() || !gf::ui::dispatchCommand::is_resolved() ||
        api->symbol(str("chatui/ClientReceiveAddLine"), &g_client_ret) != KILN_OK || !g_client_ret) {
        g_client_ret = 0;
        std::snprintf(g_client_why, sizeof g_client_why, "a part of chat.hidden is missing or unexpected on this game build");
        logf(KILN_LOG_WARN, "chat: hidden lines: %s", g_client_why);
        return;
    }
    // optional: without it a sender's entity is not known
    if (!(cst("players/roster.stride", &l.roster_stride) && cst("players/roster.bytes", &l.roster_bytes) &&
          cst("players/roster.account", &l.roster_account)))
        l.roster_account = -1;
    g_layout = l;
    g_client_ready = true;
}

bool message_ok(KilnStr channel, KilnStr data) {
    return channel.ptr && hl::valid_channel(std::string_view(channel.ptr, channel.len)) && (data.ptr || !data.len) &&
           data.len <= hl::kMaxMessage;
}
std::vector<std::string> lines_of(KilnStr channel, KilnStr data) {
    return hl::encode(std::string_view(channel.ptr, channel.len), std::string_view(data.len ? data.ptr : "", data.len),
                      g_message.fetch_add(1));
}

}  // namespace

void start(const Host& host) {
    g_host = host;
    const KilnApi* api = host.api;
    KilnBuildInfo bi{};
    bi.size = sizeof bi;
    g_is_client = api->build_info && api->build_info(&bi) == KILN_OK && bi.side == KILN_SIDE_CLIENT;
    g_add = gf::chat::chatLogAdd::address();
    g_message = static_cast<uint32_t>(now_ms()) | 1u;
    if (g_is_client) resolve_client();
    else std::snprintf(g_client_why, sizeof g_client_why, "a dedicated server has no game client");
}

void on_line(AddEvent& ev) {
    const bool server = g_server_refuses.load(std::memory_order_relaxed) || g_server_subs.load(std::memory_order_relaxed) > 0;
    const bool client = g_client_used.load(std::memory_order_relaxed);
    if (!server && !client) return;  // nothing uses hidden lines: the game's own handling
    if (server && g_host.receive_loop_call(ev.caller())) return server_line(ev);
    if (client && client_receive_call(ev.caller())) client_line(ev);
}

void on_server_step() {
    if (!g_server_in_n.load(std::memory_order_relaxed) && !g_server_waiting.load(std::memory_order_relaxed) &&
        !g_server_open.load(std::memory_order_relaxed))
        return;
    std::vector<hl::In> in;
    {
        std::lock_guard lock(g_mutex);
        in = g_server_in.take();
        g_server_in_n = 0;
    }
    const uint64_t now = now_ms();
    for (const hl::In& i : in) {
        hl::Line line;
        if (!hl::parse(i.text, &line)) continue;
        std::string whole;
        std::string_view data = line.text;
        if (line.framed) {
            std::lock_guard lock(g_mutex);
            const bool done = g_server_parts.add(i.connection, line, now, &whole);
            g_server_open = static_cast<uint32_t>(g_server_parts.open());
            if (!done) continue;
            data = whole;
        }
        KilnChatPlayer p{};
        const bool found = g_host.find_player(i.connection, 0, &p);
        deliver(KILN_SIDE_SERVER, i.connection, i.account, found ? p.entity : 0, KILN_CHAT_HIDDEN_FROM_PLAYER, line.channel, data);
    }
    for (;;) {
        ServerOut out;
        {
            std::lock_guard lock(g_mutex);
            if (!g_server_out.pop(now, &out)) break;
            g_server_waiting = static_cast<uint32_t>(g_server_out.size());
        }
        KilnChatPlayer p{};
        if (!g_server_refuses.load() && g_host.find_player(out.connection, 0, &p) &&
            g_host.add_line(p, out.line.data(), out.line.size()))
            ++g_sent;
        else
            ++g_dropped;
    }
    static uint64_t swept = 0;  // the tick thread's
    if (!g_server_open.load() || now - swept < kSweepMs) return;
    swept = now;
    std::lock_guard lock(g_mutex);
    g_server_parts.forget([](uint64_t key) {  // a sender who left takes its half messages along
        KilnChatPlayer p{};
        return !g_host.find_player(static_cast<uint32_t>(key), 0, &p);
    });
    g_server_parts.expire(now);
    g_server_open = static_cast<uint32_t>(g_server_parts.open());
}

void on_server_world_closed() {
    std::lock_guard lock(g_mutex);
    g_server_in.clear();
    g_server_out.clear();
    g_server_parts.clear();
    g_server_flood.clear();
    g_server_in_n = g_server_waiting = g_server_open = 0;
}

void on_owner_retiring(KilnOwner owner) {
    std::lock_guard lock(g_mutex);
    std::erase_if(g_subs, [&](const std::shared_ptr<Sub>& s) {
        if (s->owner != owner) return false;
        s->live.store(false);
        if (s->side == KILN_SIDE_SERVER) --g_server_subs;
        return true;
    });
    g_client_out.drop(owner);
    g_server_out.drop(owner);
    g_client_waiting = static_cast<uint32_t>(g_client_out.size());
    g_server_waiting = static_cast<uint32_t>(g_server_out.size());
}

KilnResult KILN_CALL send(KilnOwner owner, KilnStr channel, KilnStr data) {
    if (!message_ok(channel, data)) return KILN_ERR_INVALID_ARGUMENT;
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (!g_client_ready || g_client_off.load() || client_refused() || !client_world()) return KILN_ERR_UNAVAILABLE;
    if (!ensure_client()) return KILN_ERR_UNAVAILABLE;
    std::vector<std::string> lines = lines_of(channel, data);
    if (lines.empty()) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mutex);
    if (!g_client_out.push(owner, std::move(lines))) return KILN_ERR_BUFFER_TOO_SMALL;
    g_client_waiting = static_cast<uint32_t>(g_client_out.size());
    return KILN_OK;
}

KilnResult KILN_CALL send_to(KilnOwner owner, KilnEntity to, KilnStr channel, KilnStr data) {
    if (!message_ok(channel, data)) return KILN_ERR_INVALID_ARGUMENT;
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (!g_host.can_send() || g_server_refuses.load() || !g_host.hosting()) return KILN_ERR_UNAVAILABLE;
    KilnChatPlayer all[64];
    const uint32_t n = std::min<uint32_t>(g_host.players(all, 64), 64);
    const std::vector<std::string> lines = lines_of(channel, data);
    if (lines.empty()) return KILN_ERR_INVALID_ARGUMENT;
    std::vector<ServerOut> out;
    uint32_t matched = 0;
    for (uint32_t i = 0; i < n; ++i) {
        if (to && all[i].entity != to) continue;
        ++matched;
        for (const std::string& line : lines) out.push_back(ServerOut{all[i].connection, line});
    }
    if (to && !matched) return KILN_ERR_NOT_FOUND;
    if (out.empty()) return KILN_OK;  // nobody is connected
    std::lock_guard lock(g_mutex);
    if (!g_server_out.push(owner, std::move(out))) return KILN_ERR_BUFFER_TOO_SMALL;
    g_server_waiting = static_cast<uint32_t>(g_server_out.size());
    return KILN_OK;
}

KilnResult KILN_CALL subscribe(KilnOwner owner, uint32_t side, uint32_t flags, KilnStr channel, KilnChatHiddenFn fn, void* user,
                               KilnHandle* out) {
    if (!fn || !channel.ptr || !hl::valid_channel(std::string_view(channel.ptr, channel.len)) ||
        (side != KILN_SIDE_SERVER && side != KILN_SIDE_CLIENT) || (flags & ~uint32_t{KILN_CHAT_HIDDEN_KEEP}) ||
        (flags && side != KILN_SIDE_SERVER))
        return KILN_ERR_INVALID_ARGUMENT;
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (side == KILN_SIDE_CLIENT) {
        // a dedicated server has no game client: the subscription is taken and nothing ever arrives, so that a mod for
        // both sides can subscribe in one place
        if (g_is_client && !ensure_client()) return KILN_ERR_UNAVAILABLE;
    } else if (!g_host.can_receive() || !g_host.need_add_hook()) {
        return KILN_ERR_UNAVAILABLE;
    }
    auto s = std::make_shared<Sub>();
    s->owner = owner;
    s->side = side;
    s->keep = (flags & KILN_CHAT_HIDDEN_KEEP) != 0;
    s->channel.assign(channel.ptr, channel.len);
    s->fn = fn;
    s->user = user;
    std::lock_guard lock(g_mutex);
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;  // under the list's lock, as subscribe (bugs-1206)
    s->handle = g_next_handle.fetch_add(1);
    g_subs.push_back(s);
    if (side == KILN_SIDE_SERVER) ++g_server_subs;
    if (out) *out = s->handle;
    return KILN_OK;
}

KilnResult KILN_CALL unsubscribe(KilnHandle handle) {
    std::lock_guard lock(g_mutex);
    auto it = std::find_if(g_subs.begin(), g_subs.end(), [&](const auto& s) { return s->handle == handle; });
    if (it == g_subs.end()) return KILN_ERR_NOT_FOUND;
    (*it)->live.store(false);
    if ((*it)->side == KILN_SIDE_SERVER) --g_server_subs;
    g_subs.erase(it);
    return KILN_OK;
}

KilnResult KILN_CALL status(KilnChatHiddenStatus* out) {
    if (!out || out->size < sizeof(KilnChatHiddenStatus)) return KILN_ERR_INVALID_ARGUMENT;
    KilnChatHiddenStatus s{};
    s.size = sizeof s;
    auto say = [](char (&to)[128], const char* why) { std::snprintf(to, sizeof to, "%s", why); };
    {
        std::lock_guard lock(g_mutex);
        if (!g_client_ready || g_client_off.load()) {
            s.client = KILN_CHAT_HIDDEN_UNSUPPORTED;
            say(s.client_reason, g_client_why);
        }
    }
    if (s.client != KILN_CHAT_HIDDEN_UNSUPPORTED) {
        if (client_refused()) {
            s.client = KILN_CHAT_HIDDEN_REFUSED;
            say(s.client_reason, "this server refuses hidden lines");
        } else if (!client_world()) {
            s.client = KILN_CHAT_HIDDEN_NOT_IN_GAME;
            say(s.client_reason, "not in a world");
        }
    }
    if (!g_host.can_receive() || !g_host.can_send()) {
        s.server = KILN_CHAT_HIDDEN_UNSUPPORTED;
        say(s.server_reason, "kiln.chat cannot read and add a server's lines on this game build");
    } else if (g_server_refuses.load()) {
        s.server = KILN_CHAT_HIDDEN_REFUSED;
        say(s.server_reason, "this server refuses hidden lines (kiln/config/chat.json hiddenLines)");
    } else if (!g_host.hosting()) {
        s.server = KILN_CHAT_HIDDEN_NOT_IN_GAME;
        say(s.server_reason, "this game hosts no world");
    }
    s.waiting = g_client_waiting.load() + g_server_waiting.load();
    s.sent = g_sent.load();
    s.received = g_received.load();
    {
        std::lock_guard lock(g_mutex);
        s.dropped = g_dropped.load() + g_server_parts.dropped() + g_client_parts.dropped();
    }
    *out = s;
    return KILN_OK;
}

KilnResult KILN_CALL refuse(uint32_t side, uint32_t refused) {
    if (side != KILN_SIDE_SERVER && side != KILN_SIDE_CLIENT) return KILN_ERR_INVALID_ARGUMENT;
    std::atomic<bool>& flag = side == KILN_SIDE_SERVER ? g_server_refuses : g_client_refused;
    if (flag.exchange(refused != 0) == (refused != 0)) return KILN_OK;
    if (side == KILN_SIDE_SERVER) {
        if (refused && g_host.need_add_hook())
            logf(KILN_LOG_INFO, "chat: this server refuses hidden lines: players' are dropped");
        else if (refused)
            logf(KILN_LOG_WARN, "chat: this server should refuse hidden lines, but ChatLogAdd could not be hooked");
        else
            logf(KILN_LOG_INFO, "chat: hidden lines are passed on again");
        if (refused) on_server_world_closed();  // nothing of it waits any more
    } else {
        logf(KILN_LOG_INFO, "chat: the server %s hidden lines", refused ? "refuses" : "takes");
    }
    return KILN_OK;
}

}  // namespace khidden
