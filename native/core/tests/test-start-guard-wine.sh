#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The crash guard on Windows under headless Wine (start_guard_win.cpp with the core's own start_guard.cpp and common.cpp;
# no game): a process that crashes or is ended while a mod is starting, the next ones that skip it or start it once more, a
# changed file, Try again. The rules themselves are test-start-guard.sh.
#   KILN_OUT=<dir> native/core/tests/test-start-guard-wine.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
export KILN_OUT=${KILN_OUT:-$here/../../build}
"$here/../../build.sh" start-guard-check >/dev/null
work=$(mktemp -d "$KILN_OUT/start-guard-wine.XXXXXX")
cp "$KILN_OUT/cmake/bin/tests/start-guard-check.exe" "$work/"
export WINEPREFIX=$work/pfx WINEDEBUG=-all WINEDLLOVERRIDES="mscoree=;mshtml=;winedbg.exe=d"
# no window may reach the desktop: an unset WAYLAND_DISPLAY means the desktop's wayland-0
unset DISPLAY; export WAYLAND_DISPLAY=kiln-no-display
wine wineboot -i >/dev/null 2>&1
failed=0
# run <mode> <line it must print>...: one process. crash, thread, managed and kill end in the middle of the start.
run() {
    local mode=$1 out line
    shift
    out=$(cd "$work" && timeout 120 wine start-guard-check.exe "$mode" 2>&1 | tr -d '\r') || true
    for line in "$@"; do
        if grep -qxF "$line" <<<"$out"; then
            echo "PASS $mode: $line"
        else
            echo "FAIL $mode: wanted '$line', got:"
            echo "$out"
            failed=1
        fi
    done
}
crashed="RESULT skipped 1 listed 1: skipped, the game crashed while it was starting"
cut_off="RESULT skipped 1 listed 1: skipped, its start was cut off twice (the game crashed, was closed or was ended)"
fine="RESULT skipped 0 listed 0: "
# Kiln saw the crash: skipped at the next start, and at every one after it, until the file changes
run crash "RESULT started 1"
run after "$crashed"
run after "$crashed"
run changed "$fine"
# the same for a crash on another thread, and for an unhandled .NET exception
run thread "RESULT started 1"
run again "$crashed" "RESULT cleared 1 retried 1 listed 0"
run managed "RESULT started 1"
run again "$crashed" "RESULT cleared 1 retried 1 listed 0"
# ended without a crash: started once more; a start that goes through ends the watch, a second cut-off skips the mod
run kill "RESULT started 1"
run after "$fine"
run kill "RESULT started 1"
run kill "RESULT started 1"
run again "$cut_off" "RESULT cleared 1 retried 1 listed 0"
run after "$fine"
exit "$failed"
