// SPDX-License-Identifier: MIT
// kiln.characters on a game client: the character the player plays (kiln_characters.h, `local`, since 1.0).
#pragma once
#include "kiln_api.h"
#include "kiln_characters.h"

namespace local_characters {

// Client only (sigdb feature characters.local): gets ready to watch the main menu's character selection. A server does
// nothing.
void initialize(const KilnApi* api, KilnOwner owner);
// A mod uses the read (client_reads_internal.h): hooks the main menu's state function, once. Any thread.
void demand();
// The same, then the answer.
KilnResult KILN_CALL local(KilnCharacterLocal* out);

}  // namespace local_characters
