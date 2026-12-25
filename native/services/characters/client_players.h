// SPDX-License-Identifier: MIT
// kiln.characters on a game client: the players the client knows of (kiln_characters.h, `client_players`, since 1.0).
#pragma once
#include "kiln_api.h"
#include "kiln_characters.h"

namespace client_players {

// Client only (sigdb feature characters.client_players): gets ready to copy the game's player list. A server does nothing.
void initialize(const KilnApi* api, KilnOwner owner);
// A mod uses the read (client_reads_internal.h): follows the client world's steps, once. Any thread.
void demand();
// The same, then the answer.
KilnResult KILN_CALL read(KilnClientPlayer* out, uint32_t capacity, uint32_t* count);

}  // namespace client_players
