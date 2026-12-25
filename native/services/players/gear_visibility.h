// SPDX-License-Identifier: MIT
// Internal entry points for kiln.playerstate's per-slot gear visibility read/write path.
#pragma once

#include "kiln_api.h"
#include "services/kiln_playerstate.h"

namespace kiln::playerstate::gear {

void ready(const KilnApi* api, KilnOwner owner);

KilnResult KILN_CALL read(KilnEntity entity, KilnPlayerGearVisibility* out);
KilnResult KILN_CALL write(KilnOwner owner, KilnEntity entity, const KilnPlayerInputSession* session,
                           uint32_t mask, uint32_t hidden, KilnPlayerGearWriteFn callback, void* user,
                           uint64_t* ticket);

// Hands `mask`'s slots back to the player's own Hide settings (0.2.0-dev.33.4): Kiln stops holding them. Server world
// thread only; a non-NULL session must match the live connection. Nothing is written now.
KilnResult KILN_CALL release(KilnOwner owner, KilnEntity entity, const KilnPlayerInputSession* session, uint32_t mask);

// The player's "auto-collect loose loot" option as the server applies it, and a request's hold on it (1.0; the same
// copy of the player's settings as the Hide slots). Server world thread, outside a program. See KilnPlayerStateApi.
KilnResult KILN_CALL auto_collect(KilnEntity entity, uint32_t* out);
KilnResult KILN_CALL set_auto_collect(KilnOwner owner, KilnEntity entity, const KilnPlayerInputSession* session, uint32_t mode);

// The hold on the player's own Hide settings (0.2.0-dev.33.4; see gear_visibility.cpp's header comment).
// playerstate.cpp: whether the point after the game's input copy is subscribed (call before the first write).
void set_hold_point(bool available);
// Any slot held (one atomic load): lets the hook return at once.
bool holds_active();
// The server world's thread at that point (DeliverEvents): `world` is the server world's address.
void hold_point(uintptr_t world);

}  // namespace kiln::playerstate::gear
