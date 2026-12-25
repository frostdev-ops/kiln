/* SPDX-License-Identifier: MIT
 * kiln.internal.saves.terrain v1: what kiln.build's terrain pass left of the world save being built, for kiln.saves'
 * line about the game's save buffer. Kiln's own services only (the core's kiln.internal. name rule); not an ABI promise.
 */
#ifndef KILN_SAVES_TERRAIN_NOTE_H
#define KILN_SAVES_TERRAIN_NOTE_H
#include "kiln_api.h"

#define KILN_SAVES_TERRAIN_SERVICE "kiln.internal.saves.terrain"
#define KILN_SAVES_TERRAIN_VERSION 1u

typedef struct KilnSavesTerrainApi {
    KilnServiceHeader header;
    /* Tick thread, after the pass over one save's records: how many belong to an enlarged altar area, and how many of
     * those Kiln left as the game built them. */
    void(KILN_CALL* note)(uint32_t enlarged, uint32_t left_as_built);
} KilnSavesTerrainApi;

#endif
