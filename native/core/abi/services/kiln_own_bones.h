/* SPDX-License-Identifier: MIT
 * kiln.internal.own_bones v1 (since 0.2.0-dev.33.34): bones of mods' own on the player character. A bone set is the
 * player's 102 joints followed by the mod's own; for each character that wears a part on a set, kiln.visuals keeps one
 * pose of the set's skeleton, fills it every step with the character's finished joints and the set's own (rest, clips,
 * turns by code) and submits it. Registered by the kiln.visuals plugin (native/services/visuals/own_pose.cpp).
 * Kiln-internal: shared only by Kiln services and Kiln.Visuals of the same build; mods use the managed API.
 *
 * Every list replaces what that owner gave before and is taken whole or not at all. Sets and clips are the bytes of the
 * cooked files (.kbones, .kbclip; own_pose_core.h and bone_clip_core.h describe and check them). The client keeps the
 * poses; a dedicated server refuses every call (KILN_ERR_UNAVAILABLE) and reports visuals.own_bones as wrong-side.
 * Nothing is installed in the game before a character wears a part on a set. Any thread.
 *
 * Append-only table: check header.size before calling members added after v1.
 */
#ifndef KILN_OWN_BONES_H
#define KILN_OWN_BONES_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_OWN_BONES_SERVICE "kiln.internal.own_bones" /* Kiln-internal: kiln/services DLLs & Kiln.Visuals only */
#define KILN_OWN_BONES_VERSION 1u

/* KilnOwnBonesTurn.flags: what of the bone it moves; REPLACES puts it over the clips instead of adding to them */
enum {
    KILN_OWN_BONES_TURN = 1u << 0,
    KILN_OWN_BONES_PLACE = 1u << 1,
    KILN_OWN_BONES_SIZE = 1u << 2,
    KILN_OWN_BONES_REPLACES = 1u << 3,
};

/* One cooked file: a bone set or a clip. */
typedef struct KilnOwnBonesFile {
    uint32_t number;      /* the set's or clip's number (FNV-1a 32 of "mod:name"), never 0 */
    uint32_t size;        /* bytes at `bytes` */
    const uint8_t* bytes; /* the whole file; read during the call only */
    KilnStr name;         /* "mod:set" or "mod:clip", for the log; may be empty; read during the call only */
} KilnOwnBonesFile;

/* A clip one character plays. */
typedef struct KilnOwnBonesClip {
    uint32_t clip;
    int32_t order;          /* later ones lie over earlier ones */
    float weight, speed;
    float place;            /* 0 to 1: held there; NaN: it runs */
    float fade_in, fade_out; /* seconds */
    uint32_t reserved;       /* 0 */
    int64_t start_ms;        /* when it began, in milliseconds of this PC's steady clock (std::chrono::steady_clock: the
                                performance counter; not GetTickCount64, which runs apart from it) */
    int64_t end_ms;          /* when it began to end, by the same clock; 0: it plays */
} KilnOwnBonesClip;

/* A bone of a set turned by code: added in the bone's own frame, or replacing. Per bone and channel the last by order
 * wins. A bone that swings by itself takes none. */
typedef struct KilnOwnBonesTurn {
    uint32_t set;
    uint16_t joint;  /* 102 and up: the set's own bones */
    uint16_t flags;  /* KILN_OWN_BONES_* */
    int32_t order;
    float weight;
    float turn[4];   /* quaternion x, y, z, w */
    float offset[3]; /* metres */
    float scale[3];  /* factors */
} KilnOwnBonesTurn;

/* A bone as it was submitted last. */
typedef struct KilnOwnBonesDrawn {
    uint32_t size;          /* in: sizeof(the caller's struct) */
    uint32_t reserved;
    double position[3];     /* world, metres */
    float rotation[4];      /* world */
    float local_position[3]; /* relative to its parent */
    float local_rotation[4];
    float local_scale[3];
} KilnOwnBonesDrawn;

typedef struct KilnOwnBonesStatus {
    uint32_t size;      /* in: sizeof(the caller's struct) */
    uint32_t installed; /* 1: the pose stage is in the game's program */
    uint32_t sets, clips;
    uint32_t wanted;    /* character and set pairs a part or a lookup wants */
    uint32_t poses;     /* poses the service holds in the game */
    uint32_t refused;   /* pairs whose pose the game refused lately (no room, or a skeleton it can't load) */
} KilnOwnBonesStatus;

typedef struct KilnOwnBonesApi {
    KilnServiceHeader header; /* { sizeof(KilnOwnBonesApi), KILN_OWN_BONES_VERSION } */
    /* This owner's bone sets (count 0: none). KILN_ERR_INVALID_ARGUMENT: files NULL with count > 0, row_size smaller than
     * sizeof(KilnOwnBonesFile), a file that is refused (it is named in the log; one over 32 MiB is), or a set whose own
     * number isn't the row's. */
    KilnResult (KILN_CALL* set_sets)(KilnOwner owner, const KilnOwnBonesFile* files, uint32_t count, uint32_t row_size);
    /* This owner's clips, the same way. */
    KilnResult (KILN_CALL* set_clips)(KilnOwner owner, const KilnOwnBonesFile* files, uint32_t count, uint32_t row_size);
    /* The parents of the player skeleton's 102 joints (0xffff: none), for where a bone is in the character. */
    KilnResult (KILN_CALL* set_player_skeleton)(KilnOwner owner, const uint16_t* parents, uint32_t count);
    /* The clips this owner plays on one character (count 0: none). KILN_ERR_INVALID_ARGUMENT: a number that is none. */
    KilnResult (KILN_CALL* set_playing)(KilnOwner owner, KilnEntity entity, const KilnOwnBonesClip* rows, uint32_t count,
                                        uint32_t row_size);
    /* The bones this owner turns on one character (count 0: none). KILN_ERR_INVALID_ARGUMENT: a number that is none or over
     * 1000 either way. */
    KilnResult (KILN_CALL* set_turns)(KilnOwner owner, KilnEntity entity, const KilnOwnBonesTurn* rows, uint32_t count,
                                      uint32_t row_size);
    /* Where a bone of one character's set is. KILN_ERR_NOT_FOUND: no pose of that set for that character now, or no such
     * bone. */
    KilnResult (KILN_CALL* drawn)(KilnEntity entity, uint32_t set, uint32_t joint, KilnOwnBonesDrawn* out);
    /* Forgets everything `owner` gave. */
    KilnResult (KILN_CALL* clear_owner)(KilnOwner owner);
    KilnResult (KILN_CALL* status)(KilnOwnBonesStatus* out);
} KilnOwnBonesApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnOwnBonesFile) == 32 && offsetof(KilnOwnBonesFile, bytes) == 8 && offsetof(KilnOwnBonesFile, name) == 16,
              "KilnOwnBonesFile layout (x64)");
static_assert(sizeof(KilnOwnBonesClip) == 48 && offsetof(KilnOwnBonesClip, fade_out) == 24 &&
                  offsetof(KilnOwnBonesClip, start_ms) == 32 && offsetof(KilnOwnBonesClip, end_ms) == 40,
              "KilnOwnBonesClip layout (x64)");
static_assert(sizeof(KilnOwnBonesTurn) == 56 && offsetof(KilnOwnBonesTurn, order) == 8 && offsetof(KilnOwnBonesTurn, turn) == 16 &&
                  offsetof(KilnOwnBonesTurn, scale) == 44,
              "KilnOwnBonesTurn layout (x64)");
static_assert(sizeof(KilnOwnBonesDrawn) == 88 && offsetof(KilnOwnBonesDrawn, position) == 8 &&
                  offsetof(KilnOwnBonesDrawn, local_position) == 48 && offsetof(KilnOwnBonesDrawn, local_scale) == 76,
              "KilnOwnBonesDrawn layout (x64)");
static_assert(sizeof(KilnOwnBonesStatus) == 28, "KilnOwnBonesStatus layout (x64)");
static_assert(offsetof(KilnOwnBonesApi, set_sets) == 8 && offsetof(KilnOwnBonesApi, status) == 64 &&
                  sizeof(KilnOwnBonesApi) == 72,
              "KilnOwnBonesApi v1 layout (x64)");
#else
_Static_assert(sizeof(KilnOwnBonesClip) == 48 && sizeof(KilnOwnBonesTurn) == 56 && sizeof(KilnOwnBonesDrawn) == 88,
               "KilnOwnBones row layouts (x64)");
_Static_assert(offsetof(KilnOwnBonesApi, set_sets) == 8 && sizeof(KilnOwnBonesApi) == 72,
               "KilnOwnBonesApi v1 layout (x64)");
#endif
#endif /* KILN_OWN_BONES_H */
