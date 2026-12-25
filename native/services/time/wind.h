// SPDX-License-Identifier: MIT
// kiln.wind's start, called by kiln-time's plugin main (native/services/time/wind.cpp).
#pragma once
#include "kiln_api.h"

namespace kiln::wind {

// Binds the game parts and publishes kiln.wind (native/core/abi/services/kiln_wind.h). On a build where sigdb's feature
// time.wind does not resolve it says so in kiln.log and publishes nothing. `gf::bind_from(api)` comes first.
void start(const KilnApi* api, KilnOwner owner);

}  // namespace kiln::wind
