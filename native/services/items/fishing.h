// SPDX-License-Identifier: MIT
// Internal wiring between items.cpp (kiln-items.dll) and fishing.cpp (kiln.fishing v1, since 1.0).
#pragma once

#include <cstdint>
#include "kiln_api.h"

namespace kitems {

void fishing_resolve();
void fishing_ready();
void fishing_publish();
void fishing_pre();
void fishing_world_stop();
void fishing_cancel_owner(KilnOwner owner);

}  // namespace kitems
