// SPDX-License-Identifier: MIT
// The game side of step_holds.h (step_holds.cpp). Kiln-internal, this DLL.
#pragma once
#include "kiln_api.h"
#include "step_holds.h"

namespace kiln::stepholds::game {

// Tick thread, once, before playerState is registered: resolves what this build can hold inside the step and publishes
// kiln.internal.player_step_link. who: how a character key names an entity, and whether that entity's character is dead
void ready(const KilnApi* api, KilnOwner owner, const Env& who);
// bit (1 << Field): this build has the field's place in the step
uint32_t fields();
Holds& holds();
// tick thread: Holds::arm, and for stamina and mana also whether this world's control program fits. False: nothing is held
bool arm(uint64_t a, uint64_t b, uint32_t field, const Range& range);
// tick thread, every server Pre: who is in game and alive now, and the program layout of a new world
void publish();
// tick thread: a field that only the step holds, as the entity has it now (velocity, countdown, pending fall damage, root
// motion scale)
KilnResult read(KilnEntity e, uint32_t field, double* out);

}  // namespace kiln::stepholds::game
