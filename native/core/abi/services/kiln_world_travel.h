/* SPDX-License-Identifier: MIT
 * kiln.world.travel v1 (since 1.0): when a player may travel, per player. The game refuses a fast travel in the Shroud,
 * while falling, while gliding and under water; a grant takes one of those refusals away for one player, and check()
 * reads what the game and the grants say now. Kiln.Rules writes the grants of its travel rules here
 * (PlayerRules.TravelFromShroud and the other three); a native mod may add its own. Every owner's grants count together,
 * and an owner's grants end when it unloads, when the server world stops, or when it sets 0.
 *
 * The places (docs/re/world.md "When travel is allowed"): the player system's one call of players.travelRefusal (the
 * answer is changed for the player it is about, right after the call) and its test whether a travel may start while
 * another action runs, which a glide is. A client's map asks players.travelRefusal for itself, so the local player's
 * grants are applied there too (set_local). Nothing is hooked until somebody grants something.
 *
 * A player seated on a creature is not "falling" or "gliding" for these: the grants do nothing for them and the game's
 * own answer stays.
 *
 * Threads: set and check on the server world's tick thread, set_local on any thread of a client. parts on any thread. */
#ifndef KILN_WORLD_TRAVEL_H
#define KILN_WORLD_TRAVEL_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_WORLD_TRAVEL_SERVICE "kiln.world.travel"
#define KILN_WORLD_TRAVEL_VERSION 1u

/* grants (set, set_local, KilnWorldTravelCheck.grants) */
enum {
    KILN_TRAVEL_FROM_SHROUD = 1u << 0,   /* travel out of the Shroud */
    KILN_TRAVEL_WHILE_FALLING = 1u << 1, /* travel while falling */
    KILN_TRAVEL_UNDER_WATER = 1u << 2,   /* travel while under water */
    KILN_TRAVEL_WHILE_GLIDING = 1u << 3, /* travel while the glider is open */
};
#define KILN_TRAVEL_ALL_GRANTS 15u

/* refusals (KilnWorldTravelCheck.refused, game_refused) */
enum {
    KILN_TRAVEL_REFUSED_SHROUD = 1u << 0,
    KILN_TRAVEL_REFUSED_FALLING = 1u << 1,
    KILN_TRAVEL_REFUSED_WATER = 1u << 2,
    KILN_TRAVEL_REFUSED_GLIDING = 1u << 3,
    KILN_TRAVEL_REFUSED_DEAD = 1u << 4,
};

/* parts (parts()): what works on this build */
enum {
    KILN_WORLD_TRAVEL_GRANT = 1u << 0,       /* the Shroud, falling and under-water grants */
    KILN_WORLD_TRAVEL_GRANT_GLIDE = 1u << 1, /* a travel may also start while another action runs: the glider, a long fall */
    KILN_WORLD_TRAVEL_CHECK = 1u << 2,       /* check() */
};

typedef struct KilnWorldTravelCheck {
    uint32_t size;         /* set by the caller: sizeof(KilnWorldTravelCheck) */
    uint32_t known;        /* 1: the player and their state were read; 0: nothing below means anything */
    uint32_t refused;      /* KILN_TRAVEL_REFUSED_*: why a travel would be refused now (0: it may start) */
    uint32_t game_refused; /* what the game alone would say */
    uint32_t grants;       /* KILN_TRAVEL_* in force for this player (0 while mounted) */
    uint32_t mounted;      /* 1: seated on a creature (the grants do nothing) */
} KilnWorldTravelCheck;    /* 24 bytes */

typedef struct KilnWorldTravelApi {
    KilnServiceHeader header; /* { sizeof(KilnWorldTravelApi), KILN_WORLD_TRAVEL_VERSION } */
    /* KILN_WORLD_TRAVEL_* that work on this build. Any thread. */
    uint32_t(KILN_CALL* parts)(void);
    /* This owner's grants for the player `player` of the server world; 0 takes them away. KILN_ERR_INVALID_ARGUMENT:
     * player 0 or unknown bits. KILN_ERR_UNAVAILABLE: a bit whose part is off on this build, or 64 other players hold
     * grants already. KILN_ERR_WRONG_THREAD: not the tick thread. */
    KilnResult(KILN_CALL* set)(KilnOwner owner, KilnEntity player, uint32_t grants);
    /* This owner's grants for the local player of a client (its map and its own prediction); 0 takes them away. */
    KilnResult(KILN_CALL* set_local)(KilnOwner owner, uint32_t grants);
    /* What a travel of `player` would get now. KILN_ERR_UNAVAILABLE: check() does not work on this build.
     * KILN_ERR_WRONG_THREAD: not the tick thread. A player that can't be read gives KILN_OK with known 0. */
    KilnResult(KILN_CALL* check)(KilnEntity player, KilnWorldTravelCheck* out);
} KilnWorldTravelApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnWorldTravelCheck) == 24, "kiln.world.travel check record");
#endif
#endif /* KILN_WORLD_TRAVEL_H */
