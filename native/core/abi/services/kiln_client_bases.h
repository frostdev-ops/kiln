/* SPDX-License-Identifier: MIT
 * kiln.bases.client v1 (native/services/items, client only; since 1.0, mod API 1.0.0): the bases this game client knows,
 * from the client's own copy of the game's base list (read only). Guide: docs/kiln/modding/client-reads.md.
 *
 * Nothing is hooked or read until a mod's first call. That call hooks the game's UI command loop (the one place that hands
 * over the application object), so it answers KILN_ERR_NOT_FOUND until the next frame. Every call reads the game's
 * memory at once, on the client world's thread (the game's main thread). A client without a world, or a layout that no
 * longer holds, answers "unknown" (KILN_ERR_NOT_FOUND), never "no base". */
#ifndef KILN_CLIENT_BASES_H
#define KILN_CLIENT_BASES_H
#include "../kiln_api.h"

#define KILN_CLIENT_BASES_SERVICE "kiln.bases.client"
#define KILN_CLIENT_BASES_VERSION 1u

typedef struct KilnClientBase {
    uint32_t size;        /* set in out[0] to sizeof(KilnClientBase) before calling list() */
    float min[3], max[3]; /* the base's box, world metres */
    uint32_t chest_count; /* containers its flame altar lists for crafting from storage */
    uint8_t standing;     /* the local player is inside the box */
    uint8_t reserved[3];
} KilnClientBase;

typedef struct KilnClientBasesApi {
    KilnServiceHeader header; /* { sizeof(KilnClientBasesApi), KILN_CLIENT_BASES_VERSION } */
    /* Every base, *count how many (KILN_ERR_BUFFER_TOO_SMALL when capacity is less: the first capacity are filled).
     * KILN_ERR_NOT_FOUND: unknown. KILN_ERR_UNAVAILABLE: a dedicated server, or a game build not measured.
     * KILN_ERR_WRONG_THREAD: not the client world's thread. */
    KilnResult(KILN_CALL* list)(KilnClientBase* out, uint32_t capacity, uint32_t* count);
    /* The entity ids of base `index` (list()'s order, same frame), results as list(); KILN_ERR_INVALID_ARGUMENT when
     * there is no such base. */
    KilnResult(KILN_CALL* chests)(uint32_t index, uint32_t* out, uint32_t capacity, uint32_t* count);
} KilnClientBasesApi;

#endif
