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
    KILN_TRAVEL_WAIT_FOR_GROUND = 1u << 4, /* a travel the player started lands only once the destination is loaded;
                                              after 10 s without that the player stays. Never a respawn or another
                                              teleport of the game's. Needs the CAST and the WAIT part (server grants
                                              only) */
};
#define KILN_TRAVEL_ALL_GRANTS 31u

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
    KILN_WORLD_TRAVEL_CAST = 1u << 3,        /* the casts below */
    KILN_WORLD_TRAVEL_WAIT = 1u << 4,        /* the landing wait above */
};

/* ---- casts: the game's own travel action ----
 * A cast is what the game does when a player travels from the map or an altar: the character plays the travel action
 * for a few seconds, then the game moves them. cast() makes a player do it to a place of the caller's choosing;
 * cast_watch() reports every cast, the game's own included, and lets a watcher change where it goes or stop it.
 *
 * Kiln writes the player's travel request into the player system's own pass and puts back what was there in the same
 * pass, so nothing of it is left when the game refuses, the player leaves or dies, or two callers ask at once. A player
 * has one cast at a time, as the game has.
 *
 * Cancel takes effect when the game would move the player: the character plays the action to its end and stays. A cast
 * the game breaks off (the character jumped, dodged or was interrupted) ends CANCELED when no move came within 7 s.
 *
 * ---- the landing wait ----
 * The game moves a traveller in its teleport apply system. With the wait, Kiln passes that traveller over, one step at
 * a time, until the destination is loaded on the server (kiln.queries coverage, two steps in a row); the game loads it
 * meanwhile as it does for a travel whose ground search has no answer yet. Every wait has an end: after its time (10 s
 * unless said, at most 60) the traveller stays where they are, or, with LAND_ANYWAY, the game moves them as it would
 * have. It is asked for per travel (KILN_CAST_WAIT_FOR_GROUND, KILN_TELEPORT_WAIT_FOR_GROUND of kiln.world) or, for
 * the game's own travels, per player (KILN_TRAVEL_WAIT_FOR_GROUND). A player seated on a creature does not start to
 * wait. A traveller who waits is not held still. One who dies stays where they are; one who gets on a creature gives a
 * travel up, while a mod's teleport goes on. The hook goes in with the first request. */

/* KilnTravelCast.state */
enum {
    KILN_CAST_WAITING = 1,  /* asked for; the game has not taken it yet */
    KILN_CAST_CASTING = 2,  /* the character plays the travel action */
    KILN_CAST_LANDING = 3,  /* the game moves them in its next step: the last moment to change the target */
    KILN_CAST_ARRIVED = 4,
    KILN_CAST_CANCELED = 5, /* see end */
};
/* KilnTravelCast.end: why a cast is CANCELED */
enum {
    KILN_CAST_END_NONE = 0,
    KILN_CAST_END_REFUSED = 1,     /* the game would not start it: the character was busy, or a travel rule (refusal) */
    KILN_CAST_END_BY_MOD = 2,      /* cast_cancel, a replacing cast, or its owner unloaded */
    KILN_CAST_END_HIT = 3,         /* broken off, and the player lost health meanwhile */
    KILN_CAST_END_MOVED = 4,       /* broken off, and the player moved */
    KILN_CAST_END_INTERRUPTED = 5, /* broken off for no reason Kiln could see */
    KILN_CAST_END_DIED = 6,
    KILN_CAST_END_LEFT = 7,        /* the player left */
    KILN_CAST_END_MOUNTED = 8,     /* got on a creature */
    KILN_CAST_END_STOPPED = 9,     /* the server world stopped */
    KILN_CAST_END_NOT_LOADED = 11, /* the landing wait ran out: the player stayed (10 is not used) */
};
/* KilnTravelCast.flags */
enum {
    KILN_CAST_F_FROM_GAME = 1u << 0,  /* the game's own travel (map, altar), not asked for by cast() */
    KILN_CAST_F_HAS_TARGET = 1u << 1, /* target is known (the game's own: from LANDING on) */
    KILN_CAST_F_CHANGED = 1u << 2,    /* the target was set by cast_set_target or a replacing cast */
};
/* KilnTravelCastRequest.flags */
enum {
    KILN_CAST_REPLACE = 1u << 0,       /* a running cast of this player gets this target instead of an error */
    KILN_CAST_RESPECT_RULES = 1u << 1, /* the game may refuse it as it refuses a map travel (Shroud, falling, water) */
    KILN_CAST_FIND_GROUND = 1u << 2,   /* the game's own ground search near the target */
    KILN_CAST_FACE_YAW = 1u << 3,      /* face yaw_deg on arrival */
    KILN_CAST_WAIT_FOR_GROUND = 1u << 4, /* the landing waits until the destination is loaded (wait_ms) */
    KILN_CAST_LAND_ANYWAY = 1u << 5,     /* with WAIT_FOR_GROUND: when the time runs out, move them anyway */
};

typedef struct KilnTravelCastRequest {
    uint32_t size; /* sizeof(KilnTravelCastRequest) */
    uint32_t flags;
    KilnEntity player;
    float yaw_deg;
    KilnVec3 target;
    uint32_t wait_ms;  /* with KILN_CAST_WAIT_FOR_GROUND: the longest wait (0: 10000; at most 60000) */
    uint32_t reserved; /* 0 */
} KilnTravelCastRequest; /* 48 bytes */

typedef struct KilnTravelCast {
    uint32_t size; /* set by the caller of cast_read/cast_of: sizeof(KilnTravelCast) */
    uint32_t state;
    uint64_t id;
    KilnEntity player;
    uint32_t flags;
    uint32_t end;
    uint32_t refusal; /* KILN_TRAVEL_REFUSED_*: the game's travel rules, or the glide or fall the character was in; 0:
                         it was busy with something else */
    KilnVec3 target;  /* valid with KILN_CAST_F_HAS_TARGET */
    KilnVec3 from;    /* where the player stood when it started */
} KilnTravelCast;     /* 80 bytes */

/* Server tick thread. `cast` is valid for the call. During a CASTING or LANDING report a watcher may call
 * cast_set_target and cast_cancel. */
typedef void(KILN_CALL* KilnTravelCastFn)(const KilnTravelCast* cast, void* user);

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

    /* Casts (see above), all on the server world's tick thread; KILN_ERR_UNAVAILABLE without the CAST part.
     * cast: make req->player cast toward req->target. *out_cast is the new cast. KILN_ERR_UNAVAILABLE with *out_cast
     * not 0: the player already casts (that one's id) and the request has no KILN_CAST_REPLACE.
     * KILN_ERR_INVALID_ARGUMENT: player 0, a target outside the world, unknown flags, or a player seated on a
     * creature. KILN_ERR_UNAVAILABLE also for KILN_CAST_WAIT_FOR_GROUND without the WAIT part. The cast may still end
     * CANCELED: watch it or read it. */
    KilnResult(KILN_CALL* cast)(KilnOwner owner, const KilnTravelCastRequest* req, uint64_t* out_cast);
    /* A cast by id, also a while after it ended. KILN_ERR_NOT_FOUND: no such cast (or long over). */
    KilnResult(KILN_CALL* cast_read)(uint64_t cast, KilnTravelCast* out);
    /* The running cast of a player. KILN_ERR_NOT_FOUND: none that Kiln knows of (the game's own are known only while
     * somebody watches). */
    KilnResult(KILN_CALL* cast_of)(KilnEntity player, KilnTravelCast* out);
    /* Change where a running cast goes, the game's own too. KILN_ERR_NOT_FOUND: it is over. */
    KilnResult(KILN_CALL* cast_set_target)(uint64_t cast, const KilnVec3* target);
    /* Stop a running cast: the player is not moved. KILN_ERR_NOT_FOUND: it is over. */
    KilnResult(KILN_CALL* cast_cancel)(uint64_t cast);
    /* Every state change of every cast from now on goes to fn (one per owner; fn null stops). The hooks go in with the
     * first watcher or cast. */
    KilnResult(KILN_CALL* cast_watch)(KilnOwner owner, KilnTravelCastFn fn, void* user);
} KilnWorldTravelApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnWorldTravelCheck) == 24, "kiln.world.travel check record");
static_assert(sizeof(KilnTravelCastRequest) == 48, "kiln.world.travel cast request");
static_assert(sizeof(KilnTravelCast) == 80, "kiln.world.travel cast record");
#endif
#endif /* KILN_WORLD_TRAVEL_H */
