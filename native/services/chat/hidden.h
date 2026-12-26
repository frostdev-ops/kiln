// SPDX-License-Identifier: MIT
// kiln.chat's hidden lines, the game side (hidden.cpp): what it needs of chat.cpp, and what chat.cpp calls in it.
#pragma once
#include <cstddef>
#include <cstdint>

#include "game_functions/chat.g.h"
#include "kiln_api.h"
#include "services/kiln_chat.h"

namespace khidden {

// chat.cpp's parts that hidden lines use. Every member is set.
struct Host {
    const KilnApi* api = nullptr;
    KilnOwner owner = 0;
    // caller() of a ChatLogAdd call is the server's receive loop (false when this build's receive loop is unknown)
    bool (*receive_loop_call)(uintptr_t ret) = nullptr;
    // the connection record of a connection handle, else of a player entity
    bool (*find_player)(uint32_t connection, KilnEntity entity, KilnChatPlayer* out) = nullptr;
    uint32_t (*players)(KilnChatPlayer* out, uint32_t capacity) = nullptr;
    // tick thread: adds a line of type 255 in `to`'s own name, sent to their reader only; false when it was not added
    bool (*add_line)(const KilnChatPlayer& to, const char* text, size_t len) = nullptr;
    bool (*can_receive)() = nullptr;  // a server's ChatLogAdd and receive loop are known
    bool (*can_send)() = nullptr;     // a server can add lines for one player
    bool (*hosting)() = nullptr;      // a server world's GameServer has been seen
    // puts chat.cpp's link on ChatLogAdd in, if it is not there yet (a game client that only uses hidden lines)
    bool (*need_add_hook)() = nullptr;
};

void start(const Host& host);
// From chat.cpp's before-subscriber on ChatLogAdd, for a line of type 255 that Kiln is not adding itself.
void on_line(kiln::gate::functions::chat::chatLogAdd::BeforeEvent& ev);
void on_server_step();          // the tick thread, Pre
void on_server_world_closed();
void on_owner_retiring(KilnOwner owner);

// KilnChatApi's members (services/kiln_chat.h).
KilnResult KILN_CALL send(KilnOwner owner, KilnStr channel, KilnStr data);
KilnResult KILN_CALL send_to(KilnOwner owner, KilnEntity to, KilnStr channel, KilnStr data);
KilnResult KILN_CALL subscribe(KilnOwner owner, uint32_t side, uint32_t flags, KilnStr channel, KilnChatHiddenFn fn, void* user,
                               KilnHandle* out);
KilnResult KILN_CALL unsubscribe(KilnHandle handle);
KilnResult KILN_CALL status(KilnChatHiddenStatus* out);
KilnResult KILN_CALL refuse(uint32_t side, uint32_t refused);

}  // namespace khidden
