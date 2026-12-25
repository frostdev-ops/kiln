/* SPDX-License-Identifier: MIT
 * Kiln-internal bridge between Kiln.Network and the game-step holds (step_holds.h): the server tells each player what is
 * held on them inside the game's step, and their game applies the same, so what it predicts agrees with the server.
 */
#pragma once
#include "kiln_api.h"

#define KILN_PLAYER_STEP_LINK "kiln.internal.player_step_link"
#define KILN_PLAYER_STEP_LINK_VERSION 1u
#define KILN_PLAYER_STEP_SLOTS 16u /* fields a message carries; lo_hi below holds 2 floats each */

typedef struct KilnPlayerStepLink {
    KilnServiceHeader header;
    uint32_t(KILN_CALL* server_any)(void); /* 1: some player in the server world has something held */
    /* the fields held on player entity (bit per field); lo_hi[2*i], lo_hi[2*i+1]: field i's range. Any thread */
    uint32_t(KILN_CALL* server_ranges)(KilnEntity entity, float* lo_hi);
    /* a joined client: everything the server holds on this game's own player (mask 0: nothing). Main thread */
    void(KILN_CALL* client_set)(KilnEntity entity, uint32_t mask, const float* lo_hi);
    void(KILN_CALL* client_clear)(void);
} KilnPlayerStepLink;
static_assert(sizeof(KilnPlayerStepLink) == 40);
