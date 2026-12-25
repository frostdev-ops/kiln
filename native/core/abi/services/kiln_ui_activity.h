/* SPDX-License-Identifier: MIT
 * kiln.ui.activity v1 (native/services/ui, client only; since 1.0, mod API 1.0.0): what the player of this game client is
 * doing, as one answer, and whether the game has loaded the area round them. Guide: docs/kiln/modding/client-reads.md.
 *
 * Nothing is hooked, watched or read until a mod's first read(). That call starts Kiln's sampling on the game's main
 * thread and answers KILN_UI_ACTIVITY_UNKNOWN until the first sample (the next client step). Leaving a world empties
 * every sampled value. */
#ifndef KILN_UI_ACTIVITY_H
#define KILN_UI_ACTIVITY_H
#include "../kiln_api.h"

#define KILN_UI_ACTIVITY_SERVICE "kiln.ui.activity"
#define KILN_UI_ACTIVITY_VERSION 1u

/* KilnUiActivity.kind */
enum {
    KILN_UI_ACTIVITY_UNKNOWN = 0,   /* this client cannot tell (yet) */
    KILN_UI_ACTIVITY_MAIN_MENU = 1, /* the start-up screens and the main menu */
    KILN_UI_ACTIVITY_LOADING = 2,   /* a loading screen or a cutscene, or in a world whose area round the player has not loaded */
    KILN_UI_ACTIVITY_PLAYING = 3,   /* in the world, no screen open, nothing typed, alive. With ui.activity_game off the
                                     * game's text fields are not seen: also while the player types in the game's chat */
    KILN_UI_ACTIVITY_TYPING = 4,    /* in the world, and a text field of the game or of Kiln has the keyboard */
    KILN_UI_ACTIVITY_MENU = 5,      /* a screen of the game or a Kiln window has the input */
    KILN_UI_ACTIVITY_MAP = 6,       /* the world map (its own screen, or the tabbed menu's map tab) */
    KILN_UI_ACTIVITY_DEAD = 7       /* the player is dead */
};

/* KilnUiActivity.area_loaded */
enum { KILN_UI_AREA_UNKNOWN = 0, KILN_UI_AREA_NOT_LOADED = 1, KILN_UI_AREA_LOADED = 2 };

typedef struct KilnUiActivity {
    uint32_t size;       /* set to sizeof(KilnUiActivity) before calling read() */
    uint8_t kind;        /* KILN_UI_ACTIVITY_* */
    uint8_t area_loaded; /* KILN_UI_AREA_*: the game's own "ready for gameplay" mark round the player */
    uint8_t reserved[2];
} KilnUiActivity;

typedef struct KilnUiActivityApi {
    KilnServiceHeader header; /* { sizeof(KilnUiActivityApi), KILN_UI_ACTIVITY_VERSION } */
    /* KILN_OK with *out filled (set out->size first); KILN_ERR_UNAVAILABLE where the game's screens cannot be read (a
     * dedicated server, a game build without ui.screens). Any thread. */
    KilnResult(KILN_CALL* read)(KilnUiActivity* out);
} KilnUiActivityApi;

#endif
