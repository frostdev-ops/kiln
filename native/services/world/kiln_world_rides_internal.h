/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp, never an ABI promise.
 *
 * kiln.internal.world.rides v1: Kiln.Host tells kiln.world, before the first server world, that an admitted mod boards
 * riders (its assemblies call Kiln.RideSeats.Board). kiln.world then puts a ride's code hooks in as soon as a rider could
 * be admitted, at the server's start: each new hook stops every thread once, and five of them in the first ride's step
 * made one step of 90 to 145 ms. Without the call they go in when the first rider sits, as before. Every hook does nothing
 * until somebody sits.
 * Published by kiln-world.dll; resolved through the KilnApi of kiln/services DLLs and the managed host's (api.cpp).
 * A consumer takes the table only with header.version == KILN_WORLD_RIDES_INTERNAL_VERSION and header.size covering
 * what it calls.
 */
#pragma once
#include <cstdint>

#include "kiln_api.h"

#define KILN_WORLD_RIDES_INTERNAL_SERVICE "kiln.internal.world.rides"
#define KILN_WORLD_RIDES_INTERNAL_VERSION 1u

extern "C" {

typedef struct KilnWorldRidesInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnWorldRidesInternalApi), KILN_WORLD_RIDES_INTERNAL_VERSION } */
    /* Any thread. An admitted mod boards riders. Holds for the process; calling it again changes nothing. */
    void(KILN_CALL* expect_riders)(void);
} KilnWorldRidesInternalApi;

static_assert(sizeof(KilnWorldRidesInternalApi) == sizeof(KilnServiceHeader) + sizeof(void*),
              "kiln.internal.world.rides v1 layout");

}  // extern "C"
