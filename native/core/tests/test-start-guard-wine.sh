#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The crash guard on Windows under headless Wine (start_guard_win.cpp with the core's own start_guard.cpp and common.cpp;
# no game): a process that dies while a mod is starting, the next ones that skip it, a changed file, Try again. The rules
# themselves are test-start-guard.sh.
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
# run <mode> <line it must print>...: one process. "crash" ends itself in the middle of the start.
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
run crash "RESULT started 1"
run after "RESULT skipped 1 listed 1"
run after "RESULT skipped 1 listed 1"
run changed "RESULT skipped 0 listed 0"
run crash "RESULT started 1"
run again "RESULT skipped 1 listed 1" "RESULT cleared 1 retried 1 listed 0"
run after "RESULT skipped 0 listed 0"
exit "$failed"
