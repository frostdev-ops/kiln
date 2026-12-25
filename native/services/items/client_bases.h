// SPDX-License-Identifier: MIT
// kiln.bases.client (since 1.0; client_bases.cpp, ABI native/core/abi/services/kiln_client_bases.h): the bases a game
// client knows.
#pragma once
#include "kiln_api.h"

namespace client_bases {

// Publish the table (plugin main; also where the feature is off, and on a server: it answers unavailable).
KilnResult publish(const KilnApi* api, KilnOwner owner);

}  // namespace client_bases
