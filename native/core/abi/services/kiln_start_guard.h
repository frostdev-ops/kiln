/* SPDX-License-Identifier: MIT
 * kiln.start_guard v1 (in-core service, since 1.0.0): the crash guard for a mod's start.
 *
 * Whoever runs a mod's start code calls begin before it and end when it returns, however it returns. A start that never
 * returned because the process died is found at the next start. If Kiln saw that process crash, the mod is skipped from
 * then on. If it did not (a power cut, a killed process, a crash nobody could see), the mod is started once more, and is
 * skipped only when that start is cut off too. A skipped mod is tried again when its file changes or clear is called.
 * Kiln does this itself for native mods, dllmod, the hosted engines that start one mod at a time, and .NET mods. A native
 * mod that runs other mods' code from inside its own start (native.json "hosts") uses it for each of those starts, under
 * its own kind and ids: once it has done so, a crash is blamed on the mod that was starting, not on the host.
 *
 * Rules: a crash on the thread of a start is that start's; on one thread only the innermost start is blamed; else starts
 * running on two threads at once are all blamed; a host that wrote no start down is not skipped. A mod whose placed things
 * a world would lose without it is not skipped. Each side has its own list (kiln/state/start-guard/<client|server>/), and
 * a process only reads marks left by processes that are gone. This service answers in safe idle too. Any thread.
 */
#ifndef KILN_START_GUARD_H
#define KILN_START_GUARD_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_START_GUARD_SERVICE "kiln.start_guard"
#define KILN_START_GUARD_VERSION 1u

/* KilnStartMod.flags */
#define KILN_START_HOSTS 1u /* this mod runs other mods' starts from inside its own */

/* begin's *skip and KilnSkippedMod.why */
#define KILN_START_SKIPPED_CRASHED 1u /* "skipped, the game crashed while it was starting" */
#define KILN_START_SKIPPED_CUT_OFF 2u /* "skipped, its start was cut off twice (the game crashed, was closed or was ended)" */

/* What is about to start. All strings are UTF-8. */
typedef struct KilnStartMod {
    uint32_t size;          /* sizeof(KilnStartMod) */
    uint32_t flags;         /* KILN_START_* */
    KilnStr kind;           /* whose mods: "native", "dllmod", "greeneye", "kiln", ... or the caller's own word */
    KilnStr id;             /* the mod's id within its kind */
    KilnStr name;           /* for the log and the lists; may be empty */
    const KilnStr* files;   /* its DLLs or its package, full paths: when one changes, the mod is tried again */
    uint32_t file_count;    /* at most 64 */
    uint32_t reserved;      /* 0 */
    KilnStr fingerprint;    /* used instead of the files' bytes: any text that changes when the mod does; may be empty */
    const KilnStr* needed_by; /* ids of mods that do not start without this one: their things in a world count as its own */
    uint32_t needed_by_count; /* at most 1024 */
    uint32_t reserved2;     /* 0 */
} KilnStartMod;

/* One skipped mod. Strings are NUL-terminated and cut to fit. */
typedef struct KilnSkippedMod {
    uint32_t size;          /* sizeof(KilnSkippedMod) */
    char kind[32];
    char id[128];
    char name[128];
    char since[32];         /* when the start that did not finish began (RFC 3339 UTC) */
    uint32_t why;           /* KILN_START_SKIPPED_* */
} KilnSkippedMod;

typedef struct KilnStartGuardApi {
    KilnServiceHeader header;
    /* Before the mod's start code. *skip KILN_START_SKIPPED_*: do not start it, and say why in the words above. *skip 0:
     * start it, then end(*ticket). *ticket 0 with *skip 0: nothing was written down (the disk took no write); the mod
     * starts all the same. */
    KilnResult(KILN_CALL* begin)(const KilnStartMod* mod, uint64_t* ticket, uint32_t* skip);
    /* The start returned (or failed without taking the game down). KILN_OK for a ticket of 0 too. */
    KilnResult(KILN_CALL* end)(uint64_t ticket);
    /* The mods this side skips now. */
    KilnResult(KILN_CALL* count)(uint32_t* out);
    KilnResult(KILN_CALL* get)(uint32_t index, KilnSkippedMod* out);
    /* "Try again": takes one off the list. Its loader starts it at its next start. KILN_ERR_NOT_FOUND: not listed. */
    KilnResult(KILN_CALL* clear)(KilnStr kind, KilnStr id);
    /* For a host of its own runtime (.NET, a script engine) whose unhandled error ends the process where no exception
     * filter sees it: called on the thread that failed, right before the end. One small write; the starts that are running
     * then count as crashed. `code`: the host's own number for the log. */
    KilnResult(KILN_CALL* crashing)(uint32_t code);
} KilnStartGuardApi;

#ifdef __cplusplus
}
#endif
#endif /* KILN_START_GUARD_H */
