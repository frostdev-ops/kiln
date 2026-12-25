/* SPDX-License-Identifier: MIT
 * kiln.start_guard v1 (in-core service, since 1.0.0): the crash guard for a mod's start.
 *
 * Whoever runs a mod's start code calls begin before it and end when it returns, however it returns. A start that never
 * returned because the process died is found at the next start: that mod is then skipped ("skipped, the game may have
 * crashed while it was starting") until its file changes or clear is called. Kiln does this itself for native mods,
 * dllmod, the hosted engines that start one mod at a time, and .NET mods. A native mod that runs other mods' code from
 * inside its own start (native.json "hosts") uses it for each of those starts, under its own kind and ids: once it has
 * done so, a crash is blamed on the mod that was starting, not on the host.
 *
 * Rules: on one thread only the innermost start is blamed; starts running on two threads at once are all blamed; a host
 * that wrote no start down is not skipped. Each side has its own list (kiln/state/start-guard/<client|server>/), and a
 * process only reads marks left by processes that are gone. This service answers in safe idle too. Any thread.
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
    KilnStr fingerprint;    /* instead of files: any text that changes when the mod does; may be empty */
} KilnStartMod;

/* One skipped mod. Strings are NUL-terminated and cut to fit. */
typedef struct KilnSkippedMod {
    uint32_t size;          /* sizeof(KilnSkippedMod) */
    char kind[32];
    char id[128];
    char name[128];
    char since[32];         /* when the start that did not finish began (RFC 3339 UTC) */
} KilnSkippedMod;

typedef struct KilnStartGuardApi {
    KilnServiceHeader header;
    /* Before the mod's start code. *skip 1: do not start it (say "skipped, the game may have crashed while it was
     * starting"). *skip 0: start it, then end(*ticket). *ticket 0 with *skip 0: nothing was written down (the disk took
     * no write); the mod starts all the same. */
    KilnResult(KILN_CALL* begin)(const KilnStartMod* mod, uint64_t* ticket, uint32_t* skip);
    /* The start returned (or failed without taking the game down). KILN_OK for a ticket of 0 too. */
    KilnResult(KILN_CALL* end)(uint64_t ticket);
    /* The mods this side skips now. */
    KilnResult(KILN_CALL* count)(uint32_t* out);
    KilnResult(KILN_CALL* get)(uint32_t index, KilnSkippedMod* out);
    /* "Try again": takes one off the list. Its loader starts it at its next start. KILN_ERR_NOT_FOUND: not listed. */
    KilnResult(KILN_CALL* clear)(KilnStr kind, KilnStr id);
} KilnStartGuardApi;

#ifdef __cplusplus
}
#endif
#endif /* KILN_START_GUARD_H */
