#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content gamedata: a buff clone's lists are its own (buffclone_lists_test.cpp), on the host, over the real
# gamedata_clones.cpp, gamedata_bootstruct.cpp, gamedata_walk.cpp and gamedata_packs.cpp.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
echo "== buffclone-lists-test (host)"
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-unused-parameter -Wno-missing-field-initializers -D__fastcall= \
    -ffunction-sections -fdata-sections -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/buffclone_lists_test.cpp" \
    "$here/../gamedata_bootstruct.cpp" \
    "$here/../gamedata_walk.cpp" \
    "$here/../gamedata_packs.cpp" \
    -Wl,--gc-sections -o "$out/buffclone-lists-test"
ASAN_OPTIONS=detect_leaks=0 "$out/buffclone-lists-test"
