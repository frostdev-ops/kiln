/* SPDX-License-Identifier: MIT
 * kiln.internal.creature_model v1 (since 0.2.0-dev.33.31): why a creature's changed model (KilnVisualsApi.creature_models)
 * is or isn't drawn, for the line Kiln.Visuals logs when nothing shows after a while. Registered by the kiln.visuals
 * plugin (native/services/visuals/creature_model.cpp). Kiln-internal: shared only by Kiln.Visuals of the same build.
 *
 * Append-only table: check header.size before calling members added after v1.
 */
#ifndef KILN_CREATURE_MODEL_H
#define KILN_CREATURE_MODEL_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_CREATURE_MODEL_SERVICE "kiln.internal.creature_model" /* Kiln-internal: kiln.visuals & Kiln.Visuals only */
#define KILN_CREATURE_MODEL_VERSION 1u

typedef struct KilnCreatureModelApi {
    KilnServiceHeader header; /* { sizeof(KilnCreatureModelApi), KILN_CREATURE_MODEL_VERSION } */
    /* One line of plain English about this creature's change in this game: which of the two ways it is drawn (the
     * drawing program, or Kiln's own stage for a creature that is drawn once) and how often each thing that stops a
     * change happened, since the change was last set. UTF-8, NUL-terminated, cut at `cap`. KILN_ERR_NOT_FOUND: no change
     * is recorded for it. KILN_ERR_INVALID_ARGUMENT: entity 0, out NULL or cap 0. Any thread. */
    KilnResult (KILN_CALL* why)(uint32_t entity_id, char* out, uint32_t cap);
} KilnCreatureModelApi;

#ifdef __cplusplus
}
static_assert(offsetof(KilnCreatureModelApi, why) == 8 && sizeof(KilnCreatureModelApi) == 16,
              "KilnCreatureModelApi v1 layout (x64)");
#else
_Static_assert(offsetof(KilnCreatureModelApi, why) == 8 && sizeof(KilnCreatureModelApi) == 16,
               "KilnCreatureModelApi v1 layout (x64)");
#endif
#endif /* KILN_CREATURE_MODEL_H */
