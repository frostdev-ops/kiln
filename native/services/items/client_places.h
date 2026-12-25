// SPDX-License-Identifier: MIT
#ifndef KILN_CLIENT_PLACES_SERVICE_H
#define KILN_CLIENT_PLACES_SERVICE_H
#include "kiln_api.h"

namespace client_places {

// Registers kiln.places.client (on both sides; only a measured game client reads anything).
KilnResult publish(const KilnApi* api, KilnOwner owner);

}  // namespace client_places
#endif
