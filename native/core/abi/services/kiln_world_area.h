/* SPDX-License-Identifier: MIT
 * kiln.world.area v1 (since 0.2.0-dev.32.14): the server keeps a far area loaded for a while (World.KeepAreaLoaded),
 * published by kiln-world.dll next to kiln.world. Server world only: a dedicated server, or the server world of a game
 * client that hosts.
 *
 * A lease is a circle (a centre and a radius in metres) the server keeps for its owner until the owner releases it, the
 * owner retires (its mod unloads), the server world stops, or its time runs out (renew to keep it longer). Nothing is
 * kept for ever. What a lease keeps are three parts, each a sigdb feature of its own (Town Portals 2.0.4 by GreeneyeDS,
 * MIT, showed each site; docs/re/world.md "Keeping a far area"):
 *   CELLS      the game's scene cells (256 m squares) that touch the circle are not unloaded: the game asks to unload a
 *              far cell every step and kiln.world says no while a lease holds it (world.keep_area.cells). It keeps cells
 *              that are loaded; it loads none. The game loads the cells round its players and their hot points, so a
 *              lease loads a far area only with a player (RELEVANT) and keeps it after that
 *   CREATURES  spawned creatures near the centre are not despawned: the game's despawn check sees one more player
 *              standing at the centre (world.keep_area.creatures). The check's list has room for 16 points, players
 *              first: a lease whose point finds no room that step is counted in the status (creature_skipped)
 *   RELEVANT   only with a player: that player is sent the entities round the centre too. The game keeps one second
 *              streaming point per player (its "hot point", whole metres, cleared every step); kiln.world sets it before
 *              the game lists its observers, unless the game set it itself that step (a teleport takes it), or the game
 *              already sends that player less than its full range (its send factor is under 1: its game cannot keep
 *              up) (world.keep_area.relevance). One lease per player can hold it. A lease names a player slot, not a
 *              person: once that slot has been seen with a player and then without one (the player left), the lease ends
 *              (END_PLAYER_LEFT), so the next player in the slot never gets its area.
 * Since 1.0 the table also sends one player everything near again and reads how far they are sent things (resend,
 * send_range, at its end).
 * The parts are hooked when the first lease asks for them (the game's code is untouched until then); a lease gets the
 * parts this build has (`parts` of its info). A part whose hook faults is off for the process.
 *
 * Budgets: KILN_WORLD_AREA_MAX_LEASES leases on the server, KILN_WORLD_AREA_MAX_PER_OWNER per owner; radius
 * KILN_WORLD_AREA_MIN_RADIUS..KILN_WORLD_AREA_MAX_RADIUS metres; a lease lives 1..KILN_WORLD_AREA_MAX_SECONDS seconds
 * (0: KILN_WORLD_AREA_DEFAULT_SECONDS) and renew sets a new end from now.
 *
 * Threads: keep, renew and release on the tick thread (KILN_ERR_WRONG_THREAD elsewhere); info, parts and status on any
 * thread. A refusal is KILN_OK with ok = 0 in the reply and a reason (KILN_WORLD_AREA_REFUSED_*, text in reason). */
#ifndef KILN_WORLD_AREA_H
#define KILN_WORLD_AREA_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_WORLD_AREA_SERVICE "kiln.world.area"
#define KILN_WORLD_AREA_VERSION 1u

#define KILN_WORLD_AREA_MAX_LEASES 32u      /* every owner together */
#define KILN_WORLD_AREA_MAX_PER_OWNER 8u
#define KILN_WORLD_AREA_MIN_RADIUS 1.0      /* metres */
#define KILN_WORLD_AREA_MAX_RADIUS 256.0    /* metres: one scene cell */
#define KILN_WORLD_AREA_DEFAULT_SECONDS 300u
#define KILN_WORLD_AREA_MAX_SECONDS 1800u   /* 30 minutes; renew to keep longer */
#define KILN_WORLD_AREA_NO_PLAYER 0xffffffffu

/* parts (KilnWorldAreaReply.parts, KilnWorldAreaInfo.parts, parts()) */
enum {
    KILN_WORLD_AREA_CELLS = 1u << 0,
    KILN_WORLD_AREA_CREATURES = 1u << 1,
    KILN_WORLD_AREA_RELEVANT = 1u << 2,
};

/* refusals (KilnWorldAreaReply.refusal) */
enum {
    KILN_WORLD_AREA_REFUSED_NONE = 0,
    KILN_WORLD_AREA_REFUSED_NO_WORLD = 1,      /* "NoWorld": no live server world */
    KILN_WORLD_AREA_REFUSED_TOO_MANY = 2,      /* "TooMany": KILN_WORLD_AREA_MAX_LEASES are held */
    KILN_WORLD_AREA_REFUSED_OWNER_LIMIT = 3,   /* "OwnerLimit": this owner holds KILN_WORLD_AREA_MAX_PER_OWNER */
    KILN_WORLD_AREA_REFUSED_PLAYER_TAKEN = 4,  /* "PlayerTaken": another lease holds that player's second streaming point */
    KILN_WORLD_AREA_REFUSED_NO_PARTS = 5,      /* "NoParts": none of the three parts works on this build (or they faulted) */
    KILN_WORLD_AREA_REFUSED_PLAYER_SLOT = 6,   /* "PlayerSlot": the player slot is past the game's hot points */
};

/* end reasons (KilnWorldAreaInfo.end) */
enum {
    KILN_WORLD_AREA_LIVE = 0,
    KILN_WORLD_AREA_END_RELEASED = 1,
    KILN_WORLD_AREA_END_EXPIRED = 2,
    KILN_WORLD_AREA_END_OWNER_RETIRED = 3,
    KILN_WORLD_AREA_END_WORLD_STOPPED = 4,
    KILN_WORLD_AREA_END_PLAYER_LEFT = 5, /* its player's slot was seen with a player and then without (RELEVANT only) */
};

typedef struct KilnWorldAreaRequest {
    uint32_t size;        /* sizeof(KilnWorldAreaRequest) */
    uint32_t player_slot; /* the player's slot (0..15; the player entity is slot + 1) for RELEVANT, or KILN_WORLD_AREA_NO_PLAYER */
    KilnVec3 center;      /* metres, finite */
    double radius;        /* KILN_WORLD_AREA_MIN_RADIUS..KILN_WORLD_AREA_MAX_RADIUS */
    uint32_t seconds;     /* 0: KILN_WORLD_AREA_DEFAULT_SECONDS; at most KILN_WORLD_AREA_MAX_SECONDS */
    uint32_t reserved;    /* 0 */
} KilnWorldAreaRequest;   /* 48 bytes */

typedef struct KilnWorldAreaReply {
    uint32_t size;    /* set by the caller: sizeof(KilnWorldAreaReply) */
    uint32_t ok;      /* 1: *lease is held */
    uint64_t lease;   /* never 0 when ok */
    uint32_t parts;   /* KILN_WORLD_AREA_* the lease gets (RELEVANT only with a player) */
    uint32_t refusal; /* KILN_WORLD_AREA_REFUSED_* when ok = 0 */
    KilnStr reason;   /* the refusal's name ("TooMany", ...), "" when ok; constant for the process */
} KilnWorldAreaReply; /* 40 bytes */

typedef struct KilnWorldAreaInfo {
    uint32_t size;        /* set by the caller: sizeof(KilnWorldAreaInfo) */
    uint32_t end;         /* KILN_WORLD_AREA_LIVE, or KILN_WORLD_AREA_END_* */
    uint32_t parts;       /* what it gets now (a part whose hook faulted drops out) */
    uint32_t player_slot; /* as asked */
    KilnVec3 center;
    double radius;
    uint64_t ms_left;     /* milliseconds until it expires (0 once ended) */
} KilnWorldAreaInfo;      /* 56 bytes */

typedef struct KilnWorldAreaStatus {
    uint32_t size;               /* set by the caller: sizeof(KilnWorldAreaStatus) */
    uint32_t parts;              /* parts() */
    uint32_t leases;             /* live leases */
    uint32_t hooked;             /* parts whose hook is in */
    uint64_t hot_points;         /* hot points set (one per player and step) */
    uint64_t hot_skipped;        /* steps a lease's hot point was left to the game (set already, or the send factor under 1) */
    uint64_t creature_points;    /* points added to the despawn check's list */
    uint64_t creature_skipped;   /* points that found no room in that list */
    uint64_t cells_kept;         /* unload requests refused */
    uint64_t faults;             /* faults in the hooks (each turns its part off) */
} KilnWorldAreaStatus;           /* 64 bytes */

/* ---- since 1.0: what a player is sent ---- */
/* KilnWorldSendRange.flags */
enum {
    KILN_WORLD_SEND_CUT = 1u << 0,       /* the game sends this player less than the full range: its factor is under 1 */
    KILN_WORLD_SEND_RESENDING = 1u << 1, /* a resend runs: `factor` is the one from before it */
};
typedef struct KilnWorldSendRange {
    uint32_t size;  /* set by the caller: sizeof(KilnWorldSendRange) */
    uint32_t flags; /* KILN_WORLD_SEND_* */
    float factor;      /* the game's send factor for this player, 0.1 to 1: it scales the two distances below */
    float near_metres; /* from the player, within which near things are sent now; 0: not known on this build */
    float far_metres;  /* the same for the things the game sends from further off */
    uint32_t reserved;
} KilnWorldSendRange; /* 24 bytes */

typedef struct KilnWorldAreaApi {
    KilnServiceHeader header; /* { sizeof(KilnWorldAreaApi), KILN_WORLD_AREA_VERSION } */
    /* KILN_WORLD_AREA_* that work on this build and have not faulted. Any thread. */
    uint32_t(KILN_CALL* parts)(void);
    /* Takes a lease. KILN_OK with out->ok 1 and the lease, or ok 0 and the refusal. KILN_ERR_INVALID_ARGUMENT: request or
     * out NULL or short, a centre that is not finite or past the game's coordinate range (2^31 m), a radius or seconds
     * out of range, reserved not 0.
     * KILN_ERR_WRONG_THREAD: not the tick thread. */
    KilnResult(KILN_CALL* keep)(KilnOwner owner, const KilnWorldAreaRequest* request, KilnWorldAreaReply* out);
    /* A new end, `seconds` from now (0: the default). KILN_ERR_NOT_FOUND: no live lease of this owner by that id.
     * KILN_ERR_INVALID_ARGUMENT: seconds out of range. KILN_ERR_WRONG_THREAD: not the tick thread. */
    KilnResult(KILN_CALL* renew)(KilnOwner owner, uint64_t lease, uint32_t seconds);
    /* Ends it (END_RELEASED). KILN_ERR_NOT_FOUND: no live lease of this owner by that id (released twice is fine to
     * ignore). KILN_ERR_WRONG_THREAD: not the tick thread. */
    KilnResult(KILN_CALL* release)(KilnOwner owner, uint64_t lease);
    /* A lease, live or among the last 64 ended. KILN_ERR_NOT_FOUND otherwise. Any thread. */
    KilnResult(KILN_CALL* info)(uint64_t lease, KilnWorldAreaInfo* out);
    KilnResult(KILN_CALL* status)(KilnWorldAreaStatus* out);
    /* Since 1.0; check header.size. Sends the player in `player_slot` everything near them again: their send factor is
     * held at 0 for 300 ms, so their game drops what is not always sent, then it goes back (only if nothing else set
     * another meanwhile; also when the owner retires first) and the game sends it all anew. One per player: a second
     * call while one runs is KILN_OK and changes nothing. KILN_ERR_NOT_FOUND: no player in that slot;
     * KILN_ERR_UNAVAILABLE: no server world, or this build cannot; KILN_ERR_INVALID_ARGUMENT: owner 0;
     * KILN_ERR_WRONG_THREAD: not the tick thread. */
    KilnResult(KILN_CALL* resend)(KilnOwner owner, uint32_t player_slot);
    /* Since 1.0; check header.size. How far that player is sent things now. KILN_ERR_NOT_FOUND, KILN_ERR_UNAVAILABLE and
     * KILN_ERR_WRONG_THREAD as resend; KILN_ERR_INVALID_ARGUMENT: out NULL or short. */
    KilnResult(KILN_CALL* send_range)(uint32_t player_slot, KilnWorldSendRange* out);
} KilnWorldAreaApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnWorldAreaRequest) == 48 && sizeof(KilnWorldAreaReply) == 40 && sizeof(KilnWorldAreaInfo) == 56 &&
                  sizeof(KilnWorldAreaStatus) == 64 && sizeof(KilnWorldSendRange) == 24,
              "kiln.world.area records");
#endif
#endif /* KILN_WORLD_AREA_H */
